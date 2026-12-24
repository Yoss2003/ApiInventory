using System.Globalization;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Repositories;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using InventoryAPI.Models.Payments;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InventoryAPI.Services;

public class SaleService(
    IWorkFlow workFlow,
    AppDbContext db,
    IPessimisticLockRepository locks,
    IInventoryScopeService inventoryScope,
    IInventoryReservationService inventoryReservations) : WorkContainer<Sale>(workFlow), ISaleService
{
    public async Task<List<Sale>> GetVisibleSalesAsync(int companyId, int userId, bool isDeveloper)
    {
        var accessible = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: false, excludeMaster: false);
        return await db.Sales.AsNoTracking()
            .Include(s => s.SaleDetails)
            .Where(s => s.CompanyId == companyId && s.SaleDetails.Any(d =>
                db.Articles.Any(a => a.Id == d.ArticleId && accessible.Contains(a.InventoryId))))
            .OrderByDescending(s => s.SaleDate)
            .ToListAsync();
    }

    public async Task<List<SaleDetail>> GetVisibleSaleDetailsAsync(int companyId, int userId, bool isDeveloper)
    {
        var sales = await GetVisibleSalesAsync(companyId, userId, isDeveloper);
        return sales.SelectMany(s => s.SaleDetails).ToList();
    }

    public async Task<ServiceResult> CreateAuthorizedSaleAsync(Sale sale, int companyId, int userId, bool isDeveloper)
    {
        if (!SalePaymentResolver.TryResolve(sale.PaymentGroup, sale.DigitalWallet, sale.PaymentType,
            out var selectedPayment, out var paymentError))
            return ServiceResult.BadRequest(paymentError);

        sale.PaymentType = selectedPayment;
        sale.CompanyId = companyId;
        sale.UserId = userId;

        if (sale.CustomerId.HasValue)
        {
            var customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c =>
                c.Id == sale.CustomerId.Value && c.CompanyId == companyId && c.IsActive);
            if (customer is null)
                return ServiceResult.BadRequest("El cliente seleccionado no existe o está inactivo.");
            sale.CustomerName = customer.Name;
        }

        if (sale.CpeType is not (SunatCpeTypes.Invoice or SunatCpeTypes.Receipt))
            return ServiceResult.BadRequest("Selecciona boleta o factura para registrar la venta.");

        if (sale.CustomerId.HasValue && string.IsNullOrWhiteSpace(sale.BuyerDocumentNumber))
        {
            var buyer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c =>
                c.Id == sale.CustomerId.Value && c.CompanyId == companyId);
            if (buyer is not null)
            {
                sale.BuyerDocumentNumber = buyer.DocumentNumber?.Trim();
                sale.BuyerDocumentType = sale.BuyerDocumentNumber?.Length == 11 ? "6" :
                    sale.BuyerDocumentNumber?.Length == 8 ? "1" : null;
                sale.BuyerAddress ??= buyer.Address;
            }
        }

        if (sale.CpeType == SunatCpeTypes.Invoice &&
            (sale.BuyerDocumentType != "6" || sale.BuyerDocumentNumber?.Length != 11 ||
             sale.BuyerDocumentNumber.Any(ch => !char.IsDigit(ch)) ||
             string.IsNullOrWhiteSpace(sale.CustomerName) ||
             sale.CustomerName.Equals("Público general", StringComparison.OrdinalIgnoreCase)))
            return ServiceResult.BadRequest("Para emitir factura se requiere RUC de 11 dígitos y razón social.");

        if (sale.SaleDetails == null || sale.SaleDetails.Count == 0)
            return ServiceResult.BadRequest("La venta no tiene artículos.");

        if (sale.PaymentType == PaymentType.Cuotas &&
            (string.IsNullOrWhiteSpace(sale.CustomerName) ||
             sale.CustomerName.Trim().Equals("Público general", StringComparison.OrdinalIgnoreCase)))
            return ServiceResult.BadRequest("Identifica al comprador para registrar una venta a cuotas.");

        var permitted = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true, excludeMaster: false);
        foreach (var d in sale.SaleDetails)
        {
            if (!await db.Articles.AnyAsync(a => a.Id == d.ArticleId && a.CompanyId == companyId && permitted.Contains(a.InventoryId)))
                return ServiceResult.Forbid();
            d.CompanyId = companyId;
        }

        var (ok, message) = await ProcessSaleAsync(sale);
        return ok
            ? ServiceResult.Ok(new { message, saleId = sale.Id })
            : ServiceResult.BadRequest(message);
    }

    public async Task<object> GetCancellationsAsync(int companyId)
    {
        return await db.SaleCancellations.AsNoTracking()
            .Where(x => x.CompanyId == companyId)
            .Select(x => new { x.SaleId, x.CancelledAt, x.Reason })
            .ToListAsync();
    }

    public object[] GetPaymentMethods() =>
    [
        new { label = "Efectivo", value = "Efectivo" },
        new { label = "Tarjeta", value = "Tarjeta" },
        new { label = "Transferencia", value = "Transferencia" },
        new { label = "Billetera digital", value = "BilleteraDigital", wallets = new[] { "Yape", "Plin", "Bim" } },
        new { label = "Venta a Cuotas", value = "Cuotas", frequencies = new[] { "Diario", "Semanal", "Mensual" } }
    ];

    public ServiceResult SimulateInstallments(InstallmentSimulationRequest request)
    {
        if (!SaleInstallmentCalculator.TryBuild(request.TotalAmount, request.InstallmentPlan,
            SaleInstallmentCalculator.BusinessToday(), out var items, out var error))
            return ServiceResult.BadRequest(error);

        return ServiceResult.Ok(new
        {
            total = request.TotalAmount,
            downPayment = request.InstallmentPlan.DownPayment,
            financedAmount = request.TotalAmount - request.InstallmentPlan.DownPayment,
            installments = items.Select(i => new { i.InstallmentNumber, i.InstallmentAmount, i.DueDate, i.Frequency })
        });
    }

    public async Task<ServiceResult> GetSaleInstallmentsAsync(int id, int companyId, int userId, bool isDeveloper)
    {
        var sale = await db.Sales.AsNoTracking()
            .Include(x => x.SaleDetails)
            .FirstOrDefaultAsync(x => x.Id == id && x.CompanyId == companyId);
        if (sale is null) return ServiceResult.NotFound();

        var readable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: false, excludeMaster: false);
        var articleIds = sale.SaleDetails.Select(d => d.ArticleId).ToArray();
        var accessibleCount = await db.Articles.CountAsync(a => a.CompanyId == companyId &&
            articleIds.Contains(a.Id) && readable.Contains(a.InventoryId));
        if (accessibleCount != articleIds.Distinct().Count()) return ServiceResult.Forbid();

        if (sale.PaymentType != PaymentType.Cuotas)
            return ServiceResult.Conflict("La venta no corresponde a una venta a cuotas.");

        var items = await db.SaleInstallments.AsNoTracking()
            .Include(x => x.Receipts)
            .Where(x => x.SaleId == id && x.CompanyId == companyId)
            .OrderBy(x => x.InstallmentNumber)
            .ToListAsync();

        if (items.Count == 0)
            return ServiceResult.Conflict("No existe un cronograma en el nuevo sistema para esta venta. Comprueba si es un crédito histórico.");

        var cancelled = await db.SaleCancellations.AnyAsync(x => x.CompanyId == companyId && x.SaleId == id);
        var today = SaleInstallmentCalculator.BusinessToday();

        return ServiceResult.Ok(new
        {
            saleId = id,
            totalAmount = sale.TotalAmount,
            amountReceived = sale.AmountReceived,
            downPayment = items.Count == 0 ? (decimal?)null : sale.TotalAmount - items.Sum(x => x.InstallmentAmount),
            financedAmount = items.Sum(x => x.InstallmentAmount),
            balance = items.Sum(x => x.InstallmentAmount - x.PaidAmount),
            cancelled,
            installments = items.Select(x => new
            {
                x.Id,
                x.InstallmentNumber,
                x.InstallmentAmount,
                x.PaidAmount,
                balance = x.InstallmentAmount - x.PaidAmount,
                x.DueDate,
                x.Frequency,
                status = cancelled ? "Cancelled" :
                    x.PaidAmount >= x.InstallmentAmount ? "Paid" :
                    x.DueDate < today ? "Overdue" : x.PaidAmount > 0 ? "Partial" : "Pending",
                receipts = x.Receipts.OrderBy(p => p.PaidAt).Select(p => new
                {
                    p.Id,
                    p.Amount,
                    p.PaidAt,
                    paymentMethod = p.PaymentType.ToString(),
                    p.ReceivedByUserId,
                    p.Notes
                })
            })
        });
    }

    public async Task<ServiceResult> PaySaleInstallmentAsync(
        int id, int installmentId, InstallmentReceiptRequest request,
        int companyId, int userId, bool isDeveloper)
    {
        if (request.OperationKey == Guid.Empty || request.Amount <= 0 ||
            decimal.Round(request.Amount, 2) != request.Amount)
            return ServiceResult.BadRequest("El abono debe ser positivo, con máximo dos decimales y clave de operación.");

        if (string.IsNullOrWhiteSpace(request.PaymentMethod) ||
            !SalePaymentResolver.TryResolve(request.PaymentMethod, request.DigitalWallet, PaymentType.Efectivo,
                out var paymentType, out _))
            return ServiceResult.BadRequest("Selecciona un método de abono válido y su billetera cuando corresponda.");

        if (paymentType == PaymentType.Cuotas)
            return ServiceResult.BadRequest("Un abono debe utilizar un método de pago efectivo, tarjeta, transferencia o billetera.");

        if (request.Notes?.Length > 500)
            return ServiceResult.BadRequest("La observación del abono no puede superar 500 caracteres.");

        var sale = await db.Sales.AsNoTracking()
            .Include(s => s.SaleDetails)
            .FirstOrDefaultAsync(s => s.Id == id && s.CompanyId == companyId);
        if (sale is null) return ServiceResult.NotFound();

        if (sale.PaymentType != PaymentType.Cuotas)
            return ServiceResult.Conflict("La venta no corresponde a un crédito.");

        var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true, excludeMaster: false);
        foreach (var detail in sale.SaleDetails)
        {
            if (!await db.Articles.AnyAsync(a => a.CompanyId == companyId &&
                a.Id == detail.ArticleId && writable.Contains(a.InventoryId)))
                return ServiceResult.Forbid();
        }

        await using var tx = await db.Database.BeginTransactionAsync();
        var lockedSale = await locks.LockSaleAsync(id, companyId);
        if (lockedSale is null) return ServiceResult.NotFound("Venta no encontrada.");

        var installment = await locks.LockSaleInstallmentAsync(installmentId, id, companyId);
        if (installment is null) return ServiceResult.NotFound();

        var existing = await db.SaleInstallmentReceipts.AsNoTracking()
            .FirstOrDefaultAsync(p => p.OperationKey == request.OperationKey);
        if (existing != null)
        {
            if (existing.CompanyId != companyId || existing.SaleInstallmentId != installmentId ||
                existing.Amount != request.Amount || existing.PaymentType != paymentType)
                return ServiceResult.Conflict("La clave de operación ya se utilizó con otro pago.");

            return ServiceResult.Ok(new
            {
                receiptId = existing.Id,
                reused = true,
                balance = installment.InstallmentAmount - installment.PaidAmount
            });
        }

        if (await db.SaleCancellations.AnyAsync(x => x.CompanyId == companyId && x.SaleId == id))
            return ServiceResult.Conflict("No se pueden abonar cuotas de una venta anulada.");

        var received = lockedSale.AmountReceived.GetValueOrDefault();
        if (installment.PaidAmount < 0 || installment.PaidAmount > installment.InstallmentAmount)
            return ServiceResult.Conflict("La cuota tiene un saldo incoherente. Requiere revisión.");

        var recorded = await db.SaleInstallmentReceipts.AsNoTracking()
            .Where(p => p.CompanyId == companyId && p.SaleInstallmentId == installmentId)
            .SumAsync(p => (decimal?)p.Amount) ?? 0m;
        if (recorded != installment.PaidAmount)
            return ServiceResult.Conflict("Los abonos no cuadran con el saldo de la cuota. Requiere revisión.");

        if (request.Amount > installment.InstallmentAmount - installment.PaidAmount ||
            received + request.Amount > lockedSale.TotalAmount)
            return ServiceResult.Conflict("El abono supera el saldo pendiente de la cuota o de la venta.");

        var receipt = new SaleInstallmentReceipt
        {
            SaleInstallmentId = installment.Id,
            CompanyId = companyId,
            Amount = request.Amount,
            PaidAt = DateTime.UtcNow,
            PaymentType = paymentType,
            ReceivedByUserId = userId,
            Notes = request.Notes?.Trim(),
            OperationKey = request.OperationKey
        };

        installment.PaidAmount += request.Amount;
        lockedSale.AmountReceived = received + request.Amount;
        db.SaleInstallmentReceipts.Add(receipt);

        try
        {
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        catch (DbUpdateException)
        {
            return ServiceResult.Conflict("No se pudo confirmar el abono. Consulta la operación antes de reintentar.");
        }

        return ServiceResult.Ok(new
        {
            receiptId = receipt.Id,
            balance = installment.InstallmentAmount - installment.PaidAmount,
            paidAmount = installment.PaidAmount,
            totalReceived = lockedSale.AmountReceived
        });
    }

    private sealed record QuickSalePricing(
        Customer? Customer,
        CustomerBenefit? Benefit,
        CustomerTypeDiscountWriteDto? TypeDiscount,
        string CustomerName,
        decimal UnitPrice,
        decimal Total,
        decimal DiscountAmount);

    private async Task<(QuickSalePricing? Pricing, string? Error)> PrepareQuickSalePricingAsync(
        QuickSaleRequest request, int companyId, int userId, PaymentType payment)
    {
        Customer? customer = null;
        var customerName = string.IsNullOrWhiteSpace(request.CustomerName)
            ? "Público general"
            : request.CustomerName.Trim();

        if (request.CustomerId.HasValue)
        {
            customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c =>
                c.Id == request.CustomerId.Value && c.CompanyId == companyId && c.IsActive);
            if (customer is null)
                return (null, "El cliente seleccionado no existe o está inactivo.");
            customerName = customer.Name;
        }

        if (request.CustomerBenefitId.HasValue && customer is null)
            return (null, "Selecciona un cliente para utilizar uno de sus beneficios.");

        var subtotal = decimal.Round(request.Quantity * request.UnitPrice, 2, MidpointRounding.AwayFromZero);
        var total = subtotal;
        var discount = 0m;
        var unitPrice = request.UnitPrice;
        CustomerBenefit? benefit = null;
        CustomerTypeDiscountWriteDto? typeDiscount = null;

        var article = await db.Articles.AsNoTracking().FirstOrDefaultAsync(a =>
            a.Id == request.ArticleId && a.CompanyId == companyId && a.IsActive);
        if (article is null)
            return (null, "El artículo seleccionado no existe o está inactivo.");

        if (request.CustomerBenefitId.HasValue)
        {
            benefit = await db.CustomerBenefits.AsNoTracking().FirstOrDefaultAsync(x =>
                x.Id == request.CustomerBenefitId.Value &&
                x.CustomerId == customer!.Id &&
                x.CompanyId == companyId &&
                x.IsActive);
            if (benefit is null)
                return (null, "El beneficio seleccionado no pertenece al cliente o ya no está activo.");

            var today = SaleInstallmentCalculator.BusinessToday();
            if ((benefit.ValidFrom.HasValue && benefit.ValidFrom.Value > today) ||
                (benefit.ValidUntil.HasValue && benefit.ValidUntil.Value < today))
                return (null, "El beneficio seleccionado se encuentra fuera de su periodo de vigencia.");

            var (rules, _) = CustomerBenefitConditionsCodec.Read(benefit.Conditions);
            if (rules is not null)
            {
                if (rules.MinimumPurchaseAmount.HasValue && subtotal < rules.MinimumPurchaseAmount.Value)
                    return (null, $"Este beneficio requiere una compra mínima de S/ {rules.MinimumPurchaseAmount.Value:N2}.");
                if (rules.MinimumQuantity.HasValue && request.Quantity < rules.MinimumQuantity.Value)
                    return (null, $"Este beneficio requiere una cantidad mínima de {rules.MinimumQuantity.Value:N2}.");
                var customerType = CustomerTypeCatalog.Normalize(customer!.Segment);
                if (rules.CustomerTypes.Count > 0 &&
                    !rules.CustomerTypes.Contains(customerType, StringComparer.OrdinalIgnoreCase))
                    return (null, "Este beneficio no corresponde al tipo de cliente seleccionado.");
                if (rules.ArticleIds.Count > 0 && !rules.ArticleIds.Contains(article.Id))
                    return (null, "Este beneficio no aplica al artículo seleccionado.");
                if (rules.CategoryIds.Count > 0 && !rules.CategoryIds.Contains(article.CategoryId))
                    return (null, "Este beneficio no aplica a la categoría del artículo seleccionado.");
                if (rules.BrandIds.Count > 0 && (!article.BrandId.HasValue || !rules.BrandIds.Contains(article.BrandId.Value)))
                    return (null, "Este beneficio no aplica a la marca del artículo seleccionado.");
                if (rules.PaymentMethods.Count > 0 &&
                    !rules.PaymentMethods.Contains(payment.ToString(), StringComparer.OrdinalIgnoreCase))
                    return (null, "Este beneficio no aplica al método de pago seleccionado.");
            }
        }
        else if (customer is not null)
        {
            var settings = await db.CompanySettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.CompanyId == companyId);
            var customerType = CustomerTypeCatalog.Normalize(customer.Segment);
            typeDiscount = CustomerTypeDiscountService.Deserialize(settings?.CustomerTypeDiscountsJson)
                .FirstOrDefault(x => x.CustomerType.Equals(customerType, StringComparison.OrdinalIgnoreCase) &&
                    x.IsActive &&
                    (!x.ValidFrom.HasValue || x.ValidFrom.Value <= SaleInstallmentCalculator.BusinessToday()) &&
                    (!x.ValidUntil.HasValue || x.ValidUntil.Value >= SaleInstallmentCalculator.BusinessToday()));

            if (typeDiscount is not null && typeDiscount.DiscountPercentage > 0m)
            {
                var canApplyTypeDiscount =
                    await db.Users.AsNoTracking().AnyAsync(u =>
                        u.Id == userId && u.CompanyId == companyId && (u.RoleId == 1 || u.RoleId == 2)) ||
                    await db.EmployeePermissions.AsNoTracking().AnyAsync(p =>
                        p.UserId == userId && p.CompanyId == companyId && p.CanApplyDiscounts);
                if (!canApplyTypeDiscount)
                    return (null, "Tu cuenta no tiene permiso para aplicar el descuento del tipo de cliente.");

                discount = decimal.Round(
                    subtotal * typeDiscount.DiscountPercentage / 100m,
                    2, MidpointRounding.AwayFromZero);
                total = subtotal - discount;
                unitPrice = request.Quantity > 0m
                    ? decimal.Round(total / request.Quantity, 6, MidpointRounding.AwayFromZero)
                    : 0m;
            }
            else
            {
                typeDiscount = null;
            }
        }

        if (benefit is not null && CustomerBenefitTypes.IsMonetary(benefit.BenefitType))
        {
            var canApplyDiscount =
                await db.Users.AsNoTracking().AnyAsync(u =>
                    u.Id == userId && u.CompanyId == companyId && (u.RoleId == 1 || u.RoleId == 2)) ||
                await db.EmployeePermissions.AsNoTracking().AnyAsync(p =>
                    p.UserId == userId && p.CompanyId == companyId && p.CanApplyDiscounts);
            if (!canApplyDiscount)
                return (null, "Tu cuenta no tiene permiso para aplicar descuentos.");

            var value = benefit.Value ?? 0m;
            switch (benefit.BenefitType)
            {
                case CustomerBenefitTypes.PercentageDiscount:
                    discount = decimal.Round(subtotal * value / 100m, 2, MidpointRounding.AwayFromZero);
                    total = subtotal - discount;
                    break;
                case CustomerBenefitTypes.FixedDiscount:
                    discount = Math.Min(decimal.Round(value, 2, MidpointRounding.AwayFromZero), subtotal);
                    total = subtotal - discount;
                    break;
                case CustomerBenefitTypes.PreferentialPrice:
                    var preferredPrice = decimal.Round(value, 2, MidpointRounding.AwayFromZero);
                    if (preferredPrice > request.UnitPrice)
                        return (null, "El precio preferencial no puede superar el precio unitario de la venta.");
                    unitPrice = preferredPrice;
                    total = decimal.Round(request.Quantity * unitPrice, 2, MidpointRounding.AwayFromZero);
                    discount = Math.Max(0m, subtotal - total);
                    break;
            }

            total = decimal.Round(total, 2, MidpointRounding.AwayFromZero);
            discount = decimal.Round(discount, 2, MidpointRounding.AwayFromZero);
            if (total < 0m || discount < 0m)
                return (null, "El beneficio produce un importe de venta inválido.");
            if (benefit.BenefitType != CustomerBenefitTypes.PreferentialPrice)
                unitPrice = request.Quantity > 0m
                    ? decimal.Round(total / request.Quantity, 6, MidpointRounding.AwayFromZero)
                    : 0m;
            typeDiscount = null;
        }

        return (new QuickSalePricing(customer, benefit, typeDiscount, customerName, unitPrice, total, discount), null);
    }

    private static readonly JsonSerializerOptions PaymentSnapshotJsonOptions =
        new(JsonSerializerDefaults.Web);

    private const int PaymentReservationWindowMinutes = 10;

    private sealed record PaymentOrderRequestFingerprint(
        int ArticleId,
        decimal Quantity,
        decimal UnitPrice,
        string? CustomerName,
        string? Notes,
        int? CustomerId,
        int? CustomerBenefitId,
        int[] DetailIds);

    private static string ComputePaymentOrderRequestFingerprint(CreateQrPaymentOrderRequest request)
    {
        var normalized = new PaymentOrderRequestFingerprint(
            request.ArticleId,
            request.Quantity,
            request.UnitPrice,
            string.IsNullOrWhiteSpace(request.CustomerName) ? null : request.CustomerName.Trim(),
            string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            request.CustomerId,
            request.CustomerBenefitId,
            (request.DetailIds ?? []).OrderBy(x => x).ToArray());

        var json = JsonSerializer.Serialize(normalized, PaymentSnapshotJsonOptions);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    private static bool IsMatchingPaymentOrderRequest(
        PaymentOrder order,
        CreateQrPaymentOrderRequest request,
        int userId,
        string fingerprint)
    {
        if (order.CreatedByUserId != userId) return false;

        try
        {
            var snapshot = JsonSerializer.Deserialize<PaymentOrderSaleSnapshot>(
                order.SaleSnapshotJson, PaymentSnapshotJsonOptions);
            return snapshot is not null &&
                snapshot.RequestFingerprint.Equals(fingerprint, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static PaymentOrderCreateResponse ToPaymentOrderCreateResponse(
        PaymentOrder order, bool reused, int itemCount) =>
        new(order.PublicId, order.Amount, order.Currency, order.Status,
            order.CreatedAtUtc, order.ExpiresAtUtc, itemCount, reused);

    public async Task<ServiceResult> CreateQrPaymentOrderAsync(
        CreateQrPaymentOrderRequest request,
        int companyId,
        int userId,
        bool isDeveloper)
    {
        if (request is null || companyId <= 0 || userId <= 0)
            return ServiceResult.BadRequest("La solicitud, empresa y usuario son obligatorios.");
        if (request.OperationKey == Guid.Empty || request.ArticleId <= 0 ||
            request.Quantity <= 0 || request.UnitPrice < 0)
            return ServiceResult.BadRequest("Artículo, cantidad, precio y clave de operación válidos son obligatorios.");
        if (request.CustomerName?.Length > 255 || request.Notes?.Length > 500)
            return ServiceResult.BadRequest("Los datos del cliente o las observaciones superan la longitud permitida.");

        var detailIds = request.DetailIds ?? [];
        if (detailIds.Any(id => id <= 0) || detailIds.Distinct().Count() != detailIds.Count)
            return ServiceResult.BadRequest("Las series seleccionadas deben ser válidas y no repetirse.");

        var fingerprint = ComputePaymentOrderRequestFingerprint(request);
        var existingOrder = await db.PaymentOrders.AsNoTracking()
            .FirstOrDefaultAsync(x => x.CompanyId == companyId && x.IdempotencyKey == request.OperationKey);
        if (existingOrder is not null)
        {
            if (!IsMatchingPaymentOrderRequest(existingOrder, request, userId, fingerprint))
                return ServiceResult.Conflict("La clave de operación ya fue utilizada con otra solicitud o por otro usuario.");

            var existingItemCount = await db.PaymentOrderItems.CountAsync(x =>
                x.PaymentOrderId == existingOrder.Id && x.CompanyId == companyId);
            return ServiceResult.Ok(ToPaymentOrderCreateResponse(existingOrder, true, existingItemCount));
        }

        if (await db.SaleOperations.AnyAsync(x => x.OperationKey == request.OperationKey))
            return ServiceResult.Conflict("La clave de operación ya fue utilizada para registrar una venta.");

        // PaymentOrder no selecciona ambiente. La cuenta concreta se vinculará al
        // PaymentAttempt posterior, que deberá indicar Sandbox o Production explícitamente.
        var hasUsableActiveAccount = await db.CompanyPaymentAccounts.AsNoTracking()
            .AnyAsync(x => x.CompanyId == companyId &&
                x.ProviderCode == PaymentProviderCodes.Izipay &&
                x.Status == CompanyPaymentAccountStatus.Active &&
                x.MerchantCode != null && x.MerchantCode != string.Empty &&
                x.ProtectedCredentials != null && x.ProtectedCredentials != string.Empty);
        if (!hasUsableActiveAccount)
            return ServiceResult.Conflict("La empresa no tiene una afiliación Izipay activa y completa en ningún ambiente.");

        var pricingRequest = new QuickSaleRequest(
            request.ArticleId,
            request.Quantity,
            request.UnitPrice,
            request.CustomerName,
            "IzipayQr",
            request.Notes,
            request.OperationKey,
            detailIds,
            null,
            null,
            null,
            null,
            null,
            request.CustomerId,
            request.CustomerBenefitId);

        var (pricing, pricingError) = await PrepareQuickSalePricingAsync(
            pricingRequest, companyId, userId, PaymentType.IzipayQr);
        if (pricing is null)
            return ServiceResult.BadRequest(pricingError ?? "No se pudo calcular el importe del cobro.");
        if (pricing.Total <= 0m)
            return ServiceResult.BadRequest("El importe final del cobro QR debe ser mayor a cero.");

        var article = await db.Articles.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == request.ArticleId && x.CompanyId == companyId && x.IsActive);
        if (article is null)
            return ServiceResult.NotFound("El artículo no existe o está inactivo.");

        if (article.Tracking == TrackingMode.Serialized)
        {
            if (request.Quantity != decimal.Truncate(request.Quantity) ||
                detailIds.Count != (int)request.Quantity)
                return ServiceResult.BadRequest("Selecciona una serie distinta por cada unidad serializada.");
        }
        else if (detailIds.Count > 0)
        {
            return ServiceResult.BadRequest("La selección de series solo aplica a artículos serializados.");
        }

        var benefitName = (string?)null;
        var benefitType = (string?)null;
        var benefitDescription = (string?)null;
        decimal? benefitValue = null;
        if (pricing.Benefit is not null || pricing.TypeDiscount is not null)
        {
            benefitName = pricing.TypeDiscount is not null
                ? $"Descuento automático · {CustomerTypeCatalog.Labels[pricing.TypeDiscount.CustomerType]}"
                : pricing.Benefit!.Name;
            benefitType = pricing.Benefit?.BenefitType ?? CustomerBenefitTypes.PercentageDiscount;
            benefitValue = pricing.Benefit?.Value ?? pricing.TypeDiscount?.DiscountPercentage;
            benefitDescription = pricing.Benefit?.Description ??
                (pricing.TypeDiscount is not null
                    ? $"Descuento automático configurado para clientes {CustomerTypeCatalog.Labels[pricing.TypeDiscount.CustomerType]}."
                    : null);
        }

        var saleSnapshot = new PaymentOrderSaleSnapshot(
            userId,
            companyId,
            request.OperationKey,
            article.Id,
            request.Quantity,
            request.UnitPrice,
            pricing.UnitPrice,
            pricing.Total,
            pricing.CustomerName,
            pricing.Customer?.Id,
            string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            pricing.Benefit?.Id,
            benefitName,
            benefitType,
            benefitDescription,
            benefitValue,
            pricing.DiscountAmount,
            detailIds.OrderBy(x => x).ToArray(),
            fingerprint);

        var now = DateTime.UtcNow;
        var expiresAtUtc = now.AddMinutes(PaymentReservationWindowMinutes);
        var order = new PaymentOrder
        {
            PublicId = Guid.NewGuid(),
            CompanyId = companyId,
            CreatedByUserId = userId,
            IdempotencyKey = request.OperationKey,
            Amount = pricing.Total,
            Currency = "PEN",
            Status = PaymentOrderStatus.Created,
            CustomerId = pricing.Customer?.Id,
            CustomerName = pricing.CustomerName,
            Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            SaleSnapshotJson = JsonSerializer.Serialize(saleSnapshot, PaymentSnapshotJsonOptions),
            CreatedAtUtc = now
        };

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.PaymentOrders.Add(order);
            await db.SaveChangesAsync();

            db.PaymentOrderItems.Add(new PaymentOrderItem
            {
                PaymentOrderId = order.Id,
                CompanyId = companyId,
                ArticleId = article.Id,
                Quantity = request.Quantity,
                UnitPrice = pricing.UnitPrice,
                LineTotal = pricing.Total,
                TrackingModeSnapshot = article.Tracking.ToString(),
                ArticleNameSnapshot = article.Name,
                ArticleCodeSnapshot = article.Code
            });
            await db.SaveChangesAsync();

            var serializedUnits = article.Tracking == TrackingMode.Serialized
                ? new[] { new SerializedReservationSelection(article.Id, detailIds) }
                : [];
            var reservation = await inventoryReservations.ReserveAsync(
                order.Id,
                companyId,
                userId,
                isDeveloper,
                expiresAtUtc,
                serializedUnits);

            if (reservation.Status != ServiceStatus.Created)
                return reservation;

            await transaction.CommitAsync();

            return ServiceResult.Created(ToPaymentOrderCreateResponse(
                order, false, 1));
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var concurrentOrder = await db.PaymentOrders.AsNoTracking()
                .FirstOrDefaultAsync(x => x.CompanyId == companyId && x.IdempotencyKey == request.OperationKey);
            if (concurrentOrder is not null &&
                IsMatchingPaymentOrderRequest(concurrentOrder, request, userId, fingerprint))
            {
                var count = await db.PaymentOrderItems.CountAsync(x =>
                    x.PaymentOrderId == concurrentOrder.Id && x.CompanyId == companyId);
                return ServiceResult.Ok(ToPaymentOrderCreateResponse(concurrentOrder, true, count));
            }

            return ServiceResult.Conflict("No se pudo crear el checkout. Verifica el estado de la operación antes de reintentar.");
        }
    }

    public async Task<ServiceResult> GetPaymentOrderAsync(
        Guid publicId, int companyId, int userId, bool isDeveloper)
    {
        if (publicId == Guid.Empty || companyId <= 0 || userId <= 0)
            return ServiceResult.BadRequest("La referencia de la orden no es válida.");

        var order = await db.PaymentOrders.AsNoTracking()
            .FirstOrDefaultAsync(x => x.PublicId == publicId && x.CompanyId == companyId);
        if (order is null) return ServiceResult.NotFound();
        if (!isDeveloper && order.CreatedByUserId != userId)
            return ServiceResult.Forbid();

        var items = await db.PaymentOrderItems.AsNoTracking()
            .Where(x => x.PaymentOrderId == order.Id && x.CompanyId == companyId)
            .OrderBy(x => x.Id)
            .Select(x => new PaymentOrderReadItem(
                x.ArticleId,
                x.ArticleNameSnapshot,
                x.ArticleCodeSnapshot,
                x.Quantity,
                x.UnitPrice,
                x.LineTotal,
                x.TrackingModeSnapshot))
            .ToListAsync();

        return ServiceResult.Ok(new PaymentOrderReadResponse(
            order.PublicId, order.Amount, order.Currency, order.Status,
            order.CreatedAtUtc, order.ExpiresAtUtc, order.PaidAtUtc, order.CancelledAtUtc, items));
    }

    public async Task<ServiceResult> CancelPaymentOrderAsync(
        Guid publicId, int companyId, int userId, bool isDeveloper)
    {
        if (publicId == Guid.Empty || companyId <= 0 || userId <= 0)
            return ServiceResult.BadRequest("La referencia de la orden no es válida.");

        await using var transaction = await db.Database.BeginTransactionAsync();
        var order = await db.PaymentOrders.FirstOrDefaultAsync(x =>
            x.PublicId == publicId && x.CompanyId == companyId);
        if (order is null) return ServiceResult.NotFound();
        order = await locks.LockPaymentOrderAsync(order.Id, companyId);
        if (order is null) return ServiceResult.NotFound();
        if (!isDeveloper && order.CreatedByUserId != userId)
            return ServiceResult.Forbid();

        var result = await inventoryReservations.ReleaseAsync(
            order.Id, companyId, PaymentOrderStatus.Cancelled);
        if (result.Status != ServiceStatus.Ok)
            return result;

        await transaction.CommitAsync();
        return result;
    }

    public async Task<ServiceResult> QuickSaleAsync(QuickSaleRequest request, int companyId, int userId, bool isDeveloper)
    {
        if (request.OperationKey == Guid.Empty || request.ArticleId <= 0 || request.Quantity <= 0 || request.UnitPrice < 0)
            return ServiceResult.BadRequest("Artículo, cantidad y precio válidos son obligatorios.");

        if (string.IsNullOrWhiteSpace(request.PaymentMethod) ||
            !SalePaymentResolver.TryResolve(request.PaymentMethod, request.DigitalWallet, PaymentType.Efectivo,
                out var payment, out _))
            return ServiceResult.BadRequest("Método de pago inválido o billetera sin seleccionar.");

        var prior = await db.SaleOperations.FirstOrDefaultAsync(x => x.OperationKey == request.OperationKey);
        if (prior != null)
            return prior.CompanyId == companyId
                ? ServiceResult.Ok(new { saleId = prior.SaleId, reused = true })
                : ServiceResult.Conflict("Operación duplicada.");

        var (pricing, pricingError) = await PrepareQuickSalePricingAsync(request, companyId, userId, payment);
        if (pricing is null) return ServiceResult.BadRequest(pricingError ?? "No se pudo calcular el precio de la venta.");

        var credit = payment == PaymentType.Cuotas;
        var downPayment = request.DownPayment ?? 0m;
        List<SaleInstallment> schedule = [];

        if (credit)
        {
            if (string.IsNullOrWhiteSpace(pricing.CustomerName) ||
                pricing.CustomerName.Trim().Equals("Público general", StringComparison.OrdinalIgnoreCase))
                return ServiceResult.BadRequest("Identifica al cliente para registrar una venta a cuotas.");

            var creditRequest = new SaleInstallmentPlanRequest
            {
                InstallmentCount = request.InstallmentCount ?? 0,
                DownPayment = downPayment,
                Frequency = request.InstallmentFrequency ?? string.Empty,
                FirstDueDate = request.FirstDueDate
            };
            var taxableBase = decimal.Round(pricing.Total, 2, MidpointRounding.AwayFromZero);
            var igv = decimal.Round(taxableBase * 0.18m, 2, MidpointRounding.AwayFromZero);
            if (!SaleInstallmentCalculator.TryBuild(taxableBase + igv, creditRequest,
                SaleInstallmentCalculator.BusinessToday(), out schedule, out var creditError))
                return ServiceResult.BadRequest(creditError);
        }
        else if (request.InstallmentCount != null || request.DownPayment != null ||
            request.FirstDueDate != null || !string.IsNullOrWhiteSpace(request.InstallmentFrequency))
        {
            return ServiceResult.BadRequest("La configuración de cuotas solamente corresponde a ventas financiadas.");
        }

        await using var tx = await db.Database.BeginTransactionAsync();
        var article = await locks.LockArticleAsync(request.ArticleId, companyId);
        if (article == null || !article.IsActive)
            return ServiceResult.NotFound("Artículo inactivo o no encontrado.");

        var committedPrior = await db.SaleOperations.AsNoTracking()
            .FirstOrDefaultAsync(x => x.OperationKey == request.OperationKey);
        if (committedPrior != null)
            return committedPrior.CompanyId == companyId
                ? ServiceResult.Ok(new { saleId = committedPrior.SaleId, reused = true })
                : ServiceResult.Conflict("La clave de operación pertenece a otra empresa.");

        var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true, excludeMaster: false);
        if (!await writable.ContainsAsync(article.InventoryId))
            return ServiceResult.Forbid();

        var availableQuantity = await WarehouseSaleStockWriter.GetAvailableQuantityAsync(db, article);
        if (!availableQuantity.HasValue || availableQuantity.Value < request.Quantity)
            return ServiceResult.Conflict("Stock disponible insuficiente; parte del inventario puede estar reservado para un cobro pendiente.");

        if (article.Tracking.ToString() == "Serialized" && request.Quantity != decimal.Truncate(request.Quantity))
            return ServiceResult.BadRequest("Para artículos serializados se requieren unidades enteras.");

        var detailIds = request.DetailIds ?? [];
        if (article.Tracking.ToString() == "Serialized")
        {
            if (detailIds.Count != (int)request.Quantity || detailIds.Distinct().Count() != detailIds.Count)
                return ServiceResult.BadRequest("Selecciona una serie distinta por cada unidad vendida.");

            var reservedUnitIds = (await inventoryReservations
                .GetActiveReservedUnitIdsAsync(article.Id, companyId)).ToArray();
            var usable = await db.Set<ArticleDetails>().CountAsync(d => d.ArticleId == article.Id && d.IsActive &&
                detailIds.Contains(d.Id) && !reservedUnitIds.Contains(d.Id) &&
                !db.ArticleUnitOperations.Any(op => op.ArticleDetailId == d.Id && !op.IsReversed));
            if (usable != detailIds.Count)
                return ServiceResult.Conflict("Alguna de las series no está disponible.");
        }
        else if (detailIds.Count > 0)
        {
            return ServiceResult.BadRequest("La selección de series solo aplica a artículos serializados.");
        }

        var saleWarehouseId = await db.Warehouses.AsNoTracking()
            .Where(x => x.CompanyId == companyId && x.InventoryId == article.InventoryId &&
                x.IsDefault && x.IsActive)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync();
        var lotAllocation = await InventoryLotSaleAllocator.AllocateAsync(
            db, article, saleWarehouseId, request.Quantity);
        if (!lotAllocation.Success)
            return ServiceResult.Conflict(lotAllocation.Error ?? "No se pudo asignar stock por lote.");

        var modeId = credit
            ? await db.SalesModes.Where(x => x.SalesModeName == schedule[0].Frequency)
                .Select(x => x.Id).FirstOrDefaultAsync()
            : await db.SalesModes.Select(x => x.Id).OrderBy(x => x).FirstOrDefaultAsync();

        if (modeId == 0)
        {
            var mode = new SalesMode { SalesModeName = credit ? schedule[0].Frequency : "Venta mostrador" };
            db.SalesModes.Add(mode);
            await db.SaveChangesAsync();
            modeId = mode.Id;
        }

        var taxableBaseAmount = decimal.Round(pricing.Total, 2, MidpointRounding.AwayFromZero);
        var igvRate = 18m;
        var igvAmount = decimal.Round(taxableBaseAmount * igvRate / 100m, 2, MidpointRounding.AwayFromZero);
        var total = taxableBaseAmount + igvAmount;
        var cpeType = request.CpeType?.Trim();
        if (cpeType is not (SunatCpeTypes.Invoice or SunatCpeTypes.Receipt))
            return ServiceResult.BadRequest("Selecciona boleta o factura para registrar la venta.");

        var buyerDocumentType = request.BuyerDocumentType?.Trim();
        var buyerDocumentNumber = request.BuyerDocumentNumber?.Trim();
        var buyerAddress = request.BuyerAddress?.Trim();
        if (pricing.Customer is not null && string.IsNullOrWhiteSpace(buyerDocumentNumber))
        {
            buyerDocumentNumber = pricing.Customer.DocumentNumber?.Trim();
            buyerDocumentType = buyerDocumentNumber?.Length == 11 ? "6" : buyerDocumentNumber?.Length == 8 ? "1" : buyerDocumentType;
        }
        if (cpeType == SunatCpeTypes.Invoice &&
            (buyerDocumentType != "6" || buyerDocumentNumber?.Length != 11 ||
             buyerDocumentNumber.Any(ch => !char.IsDigit(ch)) ||
             string.IsNullOrWhiteSpace(pricing.CustomerName) ||
             pricing.CustomerName.Equals("Público general", StringComparison.OrdinalIgnoreCase)))
            return ServiceResult.BadRequest("Para emitir factura se requiere RUC de 11 dígitos y razón social.");

        var sale = new Sale
        {
            UserId = userId,
            CompanyId = companyId,
            SalesModeId = modeId,
            SaleDate = DateTime.UtcNow,
            CustomerName = pricing.CustomerName,
            CustomerId = pricing.Customer?.Id,
            CpeType = cpeType,
            BuyerDocumentType = buyerDocumentType,
            BuyerDocumentNumber = buyerDocumentNumber,
            BuyerAddress = buyerAddress,
            PaymentType = payment,
            TotalAmount = total,
            Notes = request.Notes,
            AmountReceived = credit ? downPayment : total,
            ChangeGiven = 0,
            SaleDetails =
            [
                new SaleDetail
                {
                    ArticleId = article.Id,
                    CompanyId = companyId,
                    Quantity = request.Quantity,
                    UnitPrice = pricing.UnitPrice,
                    SubTotal = taxableBaseAmount,
                    IgvRate = igvRate,
                    IgvAmount = igvAmount,
                    TotalWithTax = total,
                    ArticleNameSnapshot = article.Name,
                    ArticleCodeSnapshot = article.Code,
                    MeasurementUnitSnapshot = article.MeasurementUnit
                }
            ]
        };

        db.Sales.Add(sale);
        var stockResult = await WarehouseSaleStockWriter.ApplyDeltaAsync(db, article, -request.Quantity);
        if (!stockResult.Success)
            return ServiceResult.Conflict(stockResult.Error ?? "No se pudo descontar el stock del almacén.");
        if (lotAllocation.IsLotTracked && stockResult.WarehouseId != saleWarehouseId)
            return ServiceResult.Conflict("El almacén cambió durante la venta; no se confirmó la asignación de lotes.");

        if (article.Tracking.ToString() == "Serialized" &&
            await db.Set<ArticleDetails>().CountAsync(d => d.ArticleId == article.Id &&
                detailIds.Contains(d.Id) && d.WarehouseId == stockResult.WarehouseId) != detailIds.Count)
            return ServiceResult.Conflict("Una de las series no se encuentra en el almacén del que se está descontando stock.");

        await db.SaveChangesAsync();
        if (lotAllocation.IsLotTracked)
            db.SaleDetailLotAllocations.AddRange(InventoryLotSaleAllocator.CreateRecordsForDetails(
                companyId, sale.Id, sale.SaleDetails, lotAllocation.Slices));

        await QueueSunatDocumentAsync(sale, schedule);

        if (pricing.Customer is not null &&
            (pricing.Benefit is not null || pricing.TypeDiscount is not null))
        {
            var typeName = pricing.TypeDiscount is not null
                ? $"Descuento automático · {CustomerTypeCatalog.Labels[pricing.TypeDiscount.CustomerType]}"
                : pricing.Benefit!.Name;
            var type = pricing.Benefit?.BenefitType ?? CustomerBenefitTypes.PercentageDiscount;
            var value = pricing.Benefit?.Value ?? pricing.TypeDiscount?.DiscountPercentage;
            var description = pricing.Benefit?.Description ??
                (pricing.TypeDiscount is not null
                    ? $"Descuento automático configurado para clientes {CustomerTypeCatalog.Labels[pricing.TypeDiscount.CustomerType]}."
                    : null);

            db.SaleCustomerBenefitUsages.Add(new SaleCustomerBenefitUsage
            {
                SaleId = sale.Id,
                CustomerId = pricing.Customer.Id,
                CustomerBenefitId = pricing.Benefit?.Id,
                CompanyId = companyId,
                BenefitNameSnapshot = typeName,
                BenefitTypeSnapshot = type,
                BenefitDescriptionSnapshot = description,
                BenefitValueSnapshot = value,
                DiscountAmount = pricing.DiscountAmount,
                AppliedAtUtc = DateTime.UtcNow
            });
        }

        var employeeId = await db.Employees
            .Where(e => e.CompanyId == companyId && e.UserId == userId)
            .Select(e => (int?)e.Id)
            .FirstOrDefaultAsync();

        db.Movements.Add(new Movement
        {
            ArticleId = article.Id,
            CompanyId = companyId,
            WarehouseId = stockResult.WarehouseId,
            EmployeeId = employeeId,
            ActionId = 2,
            MovementDate = DateTime.UtcNow,
            Amount = request.Quantity,
            Recipient = sale.CustomerName,
            PaymentMethod = payment.ToString(),
            SalePrice = pricing.UnitPrice,
            Observation = request.Notes,
            DocumentNumber = $"VENTA-{sale.Id}"
        });

        foreach (var detailId in detailIds)
        {
            db.ArticleUnitOperations.Add(new ArticleUnitOperation
            {
                CompanyId = companyId,
                ArticleId = article.Id,
                ArticleDetailId = detailId,
                SaleId = sale.Id,
                CreatedAt = DateTime.UtcNow
            });
            var detail = await db.Set<ArticleDetails>().FirstAsync(d => d.Id == detailId && d.ArticleId == article.Id);
            detail.WarehouseId = null;
        }

        db.SaleOperations.Add(new SaleOperation { OperationKey = request.OperationKey, SaleId = sale.Id, CompanyId = companyId });

        foreach (var installment in schedule)
        {
            installment.SaleId = sale.Id;
            installment.CompanyId = companyId;
        }
        db.SaleInstallments.AddRange(schedule);

        try
        {
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        catch (DbUpdateException)
        {
            return ServiceResult.Conflict("No se pudo confirmar la venta. Verifica si ya existe la clave de operación antes de reintentar.");
        }

        return ServiceResult.Ok(new
        {
            saleId = sale.Id,
            total,
            taxableBase = taxableBaseAmount,
            igvRate,
            igvAmount,
            cpeType,
            amountReceived = sale.AmountReceived,
            financedAmount = credit ? total - downPayment : 0m,
            installmentCount = schedule.Count
        });
    }

    public async Task<ServiceResult> CancelSaleAsync(int id, CancelSaleRequest request, int companyId, int userId, bool isDeveloper)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
            return ServiceResult.BadRequest("Escribe un motivo.");

        await using var tx = await db.Database.BeginTransactionAsync();
        var lockedSale = await locks.LockSaleAsync(id, companyId);
        if (lockedSale is null) return ServiceResult.NotFound("Venta no encontrada.");

        var received = lockedSale?.AmountReceived.GetValueOrDefault();
        var sale = await db.Sales.Include(x => x.SaleDetails)
            .FirstOrDefaultAsync(s => s.Id == id && s.CompanyId == companyId);
        if (sale is null) return ServiceResult.NotFound();

        var allowed = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true, excludeMaster: false);
        foreach (var detail in sale.SaleDetails)
        {
            if (!await db.Articles.AnyAsync(a => a.Id == detail.ArticleId && allowed.Contains(a.InventoryId)))
                return ServiceResult.Forbid();
        }

        if (await db.SaleCancellations.AnyAsync(c => c.SaleId == id))
            return ServiceResult.Conflict("Venta ya anulada.");

        if (sale.PaymentType == PaymentType.Cuotas)
        {
            var schedule = await db.SaleInstallments
                .Where(i => i.SaleId == id && i.CompanyId == companyId)
                .ToListAsync();
            if (schedule.Count == 0)
                return ServiceResult.Conflict("Crédito sin cronograma en el libro nuevo: requiere revisión antes de anular.");

            var installmentIds = schedule.Select(i => i.Id).ToArray();
            if (sale.AmountReceived.GetValueOrDefault() > 0 ||
                schedule.Any(i => i.PaidAmount > 0) ||
                await db.SaleInstallmentReceipts.AnyAsync(p => p.CompanyId == companyId &&
                    installmentIds.Contains(p.SaleInstallmentId)))
                return ServiceResult.Conflict("La venta a cuotas tiene cobros registrados. Gestiona los reembolsos antes de anularla.");
        }

        var lotAllocations = await db.SaleDetailLotAllocations
            .Where(x => x.CompanyId == companyId && x.SaleId == id)
            .ToListAsync();
        foreach (var group in lotAllocations.GroupBy(x => x.InventoryLotId).OrderBy(x => x.Key))
        {
            InventoryLot? lot;
            if (string.Equals(db.Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal))
            {
                lot = await db.InventoryLots.FromSqlInterpolated($"""
                    SELECT * FROM "InventoryLots"
                    WHERE "Id" = {group.Key} AND "CompanyId" = {companyId}
                    FOR UPDATE
                    """).SingleOrDefaultAsync();
            }
            else
            {
                lot = await db.InventoryLots.SingleOrDefaultAsync(x =>
                    x.Id == group.Key && x.CompanyId == companyId);
            }

            if (lot is null || lot.WarehouseId != group.First().WarehouseId ||
                lot.AvailableQuantity + group.Sum(x => x.Quantity) > lot.ReceivedQuantity)
                return ServiceResult.Conflict("No se puede reponer un lote original: falta el lote o su saldo cambió. La anulación no se aplicó.");

            lot.AvailableQuantity += group.Sum(x => x.Quantity);
        }

        var keys = sale.SaleDetails.Select(d => d.ArticleId).Distinct().OrderBy(x => x).ToArray();
        foreach (var articleId in keys)
        {
            var article = await locks.LockArticleAsync(articleId, companyId);
            if (article is null)
                return ServiceResult.NotFound("Falta uno de los artículos de la venta.");

            var quantity = sale.SaleDetails.Where(d => d.ArticleId == articleId).Sum(d => d.Quantity);
            var originalWarehouseId = await db.Movements.AsNoTracking()
                .Where(m => m.CompanyId == companyId && m.ArticleId == articleId &&
                    m.ActionId == 2 && m.DocumentNumber == $"VENTA-{id}")
                .OrderBy(m => m.Id)
                .Select(m => m.WarehouseId)
                .FirstOrDefaultAsync();
            var stockResult = await WarehouseSaleStockWriter.ApplyDeltaAsync(
                db, article, quantity, originalWarehouseId);
            if (!stockResult.Success)
                return ServiceResult.Conflict(stockResult.Error ?? "No se pudo reponer el stock del almacén original.");

            db.Movements.Add(new Movement
            {
                ArticleId = article.Id,
                CompanyId = companyId,
                WarehouseId = stockResult.WarehouseId,
                ActionId = 1,
                MovementDate = DateTime.UtcNow,
                Amount = quantity,
                Observation = $"Anulación de venta #{id}: {request.Reason.Trim()}"
            });
        }

        var soldUnits = await db.ArticleUnitOperations.Where(u => u.SaleId == id && !u.IsReversed).ToListAsync();
        foreach (var soldUnit in soldUnits)
        {
            soldUnit.IsReversed = true;
            soldUnit.ReversedAt = DateTime.UtcNow;
            var restoredWarehouseId = await db.Movements.AsNoTracking()
                .Where(m => m.CompanyId == companyId && m.ArticleId == soldUnit.ArticleId &&
                    m.ActionId == 2 && m.DocumentNumber == $"VENTA-{id}")
                .OrderBy(m => m.Id)
                .Select(m => m.WarehouseId)
                .FirstOrDefaultAsync();
            var detail = await db.Set<ArticleDetails>().FirstAsync(d => d.Id == soldUnit.ArticleDetailId && d.ArticleId == soldUnit.ArticleId);
            detail.WarehouseId = restoredWarehouseId;
        }

        db.SaleCancellations.Add(new SaleCancellation
        {
            SaleId = id,
            CompanyId = companyId,
            CancelledByUserId = userId,
            CancelledAt = DateTime.UtcNow,
            Reason = request.Reason.Trim()
        });

        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return ServiceResult.Ok(new { message = "Venta anulada, stock devuelto e historial conservado." });
    }

    public async Task<(bool Success, string Message)> ProcessSaleAsync(Sale sale)
    {
        if (sale.PaymentType == PaymentType.IzipayQr)
            return (false, "Los cobros Izipay deben confirmarse mediante una orden de pago validada por el proveedor.");

        if (sale.SaleDetails == null || sale.SaleDetails.Count == 0 || sale.CompanyId <= 0 || sale.UserId <= 0)
            return (false, "Venta sin usuario, empresa o artículos.");
        if (sale.SaleDetails.Any(d => d.ArticleId <= 0 || d.Quantity <= 0 || d.UnitPrice < 0))
            return (false, "Todos los artículos requieren identificador, cantidad positiva y precio no negativo.");
        if (!Enum.IsDefined(sale.PaymentType))
            return (false, "Método de pago desconocido.");
        if (!await db.Users.AnyAsync(u => u.Id == sale.UserId &&
            (u.CompanyId == sale.CompanyId || u.RoleId == 1) && u.IsActive))
            return (false, "Usuario vendedor no autorizado.");

        foreach (var d in sale.SaleDetails)
        {
            d.SubTotal = decimal.Round(d.Quantity * d.UnitPrice, 2, MidpointRounding.AwayFromZero);
            d.IgvRate = 18m;
            d.IgvAmount = decimal.Round(d.SubTotal * d.IgvRate / 100m, 2, MidpointRounding.AwayFromZero);
            d.TotalWithTax = d.SubTotal + d.IgvAmount;
        }
        var total = sale.SaleDetails.Sum(d => d.TotalWithTax);
        if (total <= 0)
            return (false, "La venta debe tener un importe mayor a cero.");
        sale.TotalAmount = total;

        List<SaleInstallment> schedule = [];
        if (sale.PaymentType == PaymentType.Cuotas)
        {
            if (!SaleInstallmentCalculator.TryBuild(total, sale.InstallmentPlan, SaleInstallmentCalculator.BusinessToday(),
                out schedule, out var error))
                return (false, error);
            sale.AmountReceived = sale.InstallmentPlan!.DownPayment;
            sale.ChangeGiven = 0m;
        }
        else if (sale.InstallmentPlan != null)
            return (false, "El cronograma solo se puede configurar para ventas a cuotas.");
        else if (sale.AmountReceived < 0 || sale.ChangeGiven < 0)
            return (false, "Los importes recibidos y de vuelto no pueden ser negativos.");

        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            if (sale.SalesModeId <= 0)
            {
                var modeName = sale.PaymentType == PaymentType.Cuotas ? schedule[0].Frequency : "Venta mostrador";
                var mode = await db.SalesModes.FirstOrDefaultAsync(m => m.SalesModeName == modeName);
                if (mode == null)
                {
                    mode = new SalesMode { SalesModeName = modeName };
                    db.SalesModes.Add(mode);
                    await db.SaveChangesAsync();
                }
                sale.SalesModeId = mode.Id;
            }
            else if (!await db.SalesModes.AnyAsync(m => m.Id == sale.SalesModeId))
                return (false, "La modalidad de venta indicada no existe.");

            var summary = sale.SaleDetails.GroupBy(d => d.ArticleId).OrderBy(g => g.Key)
                .Select(g => new { ArticleId = g.Key, Quantity = g.Sum(d => d.Quantity) }).ToArray();
            var locked = new Dictionary<int, Article>();
            var warehouseIds = new Dictionary<int, int?>();
            var lotAllocations = new Dictionary<int, InventoryLotSaleAllocator.AllocationResult>();
            foreach (var item in summary)
            {
                var article = await locks.LockArticleAsync(item.ArticleId, sale.CompanyId);
                if (article == null || !article.IsActive)
                    return (false, $"Artículo #{item.ArticleId} no disponible.");
                if (article.Tracking.ToString() == "Serialized")
                    return (false, "La venta de artículos serializados debe identificar sus series. Utiliza POS con selección de unidades.");
                var availableQuantity = await WarehouseSaleStockWriter.GetAvailableQuantityAsync(db, article);
                if (!availableQuantity.HasValue || item.Quantity > availableQuantity.Value)
                    return (false, $"Stock disponible insuficiente de {article.Name}; existen unidades reservadas para pagos pendientes.");

                var warehouseId = await db.Warehouses.AsNoTracking()
                    .Where(x => x.CompanyId == sale.CompanyId && x.InventoryId == article.InventoryId &&
                        x.IsDefault && x.IsActive)
                    .Select(x => (int?)x.Id)
                    .SingleOrDefaultAsync();
                var allocation = await InventoryLotSaleAllocator.AllocateAsync(
                    db, article, warehouseId, item.Quantity);
                if (!allocation.Success)
                    return (false, allocation.Error ?? $"No se pudo asignar stock por lote de {article.Name}.");
                lotAllocations[article.Id] = allocation;
                locked[article.Id] = article;
            }

            foreach (var item in summary)
            {
                var stockResult = await WarehouseSaleStockWriter.ApplyDeltaAsync(
                    db, locked[item.ArticleId], -item.Quantity);
                if (!stockResult.Success)
                    return (false, stockResult.Error ?? $"No se pudo descontar el stock de {locked[item.ArticleId].Name}.");
                warehouseIds[item.ArticleId] = stockResult.WarehouseId;
                if (lotAllocations[item.ArticleId].IsLotTracked &&
                    stockResult.WarehouseId != lotAllocations[item.ArticleId].Slices.FirstOrDefault()?.Lot.WarehouseId)
                    return (false, "El almacén cambió durante la venta; no se confirmó la asignación de lotes.");
            }

            sale.Id = 0;
            sale.SaleDate = DateTime.UtcNow;
            sale.TotalAmount = total;
            foreach (var detail in sale.SaleDetails)
            {
                detail.Id = 0;
                detail.SaleId = 0;
                detail.CompanyId = sale.CompanyId;
            }
            db.Sales.Add(sale);
            await db.SaveChangesAsync();
            foreach (var detailGroup in sale.SaleDetails.GroupBy(x => x.ArticleId))
            {
                var allocation = lotAllocations[detailGroup.Key];
                if (allocation.IsLotTracked)
                    db.SaleDetailLotAllocations.AddRange(InventoryLotSaleAllocator.CreateRecordsForDetails(
                        sale.CompanyId, sale.Id, detailGroup.ToArray(), allocation.Slices).ToArray());
            }
            await QueueSunatDocumentAsync(sale, schedule);

            foreach (var item in schedule)
            {
                item.SaleId = sale.Id;
                item.CompanyId = sale.CompanyId;
            }
            db.SaleInstallments.AddRange(schedule);

            foreach (var detail in sale.SaleDetails)
            {
                db.Movements.Add(new Movement
                {
                    ArticleId = detail.ArticleId,
                    CompanyId = sale.CompanyId,
                    WarehouseId = warehouseIds[detail.ArticleId],
                    ActionId = 2,
                    MovementDate = DateTime.UtcNow,
                    Amount = detail.Quantity,
                    Recipient = string.IsNullOrWhiteSpace(sale.CustomerName) ? "Público general" : sale.CustomerName,
                    PaymentMethod = sale.PaymentType.ToString(),
                    SalePrice = detail.UnitPrice,
                    DocumentNumber = $"VENTA-{sale.Id}",
                    Observation = sale.Notes
                });
            }
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return (true, "Venta, stock, movimientos y cronograma confirmados.");
        }
        catch (DbUpdateException)
        {
            return (false, "La venta no pudo registrarse; se revirtió la operación.");
        }
    }
    private async Task QueueSunatDocumentAsync(Sale sale, IReadOnlyCollection<SaleInstallment> installments)
    {
        if (sale.CpeType is not (SunatCpeTypes.Invoice or SunatCpeTypes.Receipt))
            throw new InvalidOperationException("La venta no tiene un tipo de comprobante SUNAT.");

        var company = await db.Companies.AsNoTracking().FirstAsync(x => x.Id == sale.CompanyId);
        var issuerRuc = SunatIssuerValidator.ValidateAndNormalize(company.Ruc);
        if (string.IsNullOrWhiteSpace(company.BusinessName))
            throw new InvalidOperationException("La razón social del emisor no está configurada. Completa los datos de la empresa antes de emitir comprobantes SUNAT.");

        var settings = await db.CompanySunatSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.CompanyId == sale.CompanyId);
        var articleIds = sale.SaleDetails.Select(d => d.ArticleId).Distinct().ToArray();
        var articleSnapshots = await db.Articles.AsNoTracking()
            .Where(a => articleIds.Contains(a.Id))
            .Select(a => new { a.Id, a.Name, a.Code, a.MeasurementUnit })
            .ToDictionaryAsync(a => a.Id);
        foreach (var detail in sale.SaleDetails)
        {
            if (!articleSnapshots.TryGetValue(detail.ArticleId, out var articleSnapshot)) continue;
            detail.ArticleNameSnapshot ??= articleSnapshot.Name;
            detail.ArticleCodeSnapshot ??= articleSnapshot.Code;
            detail.MeasurementUnitSnapshot ??= articleSnapshot.MeasurementUnit;
        }
        var issueLocal = DateTime.UtcNow.AddHours(-5);
        var isCredit = sale.PaymentType == PaymentType.Cuotas;
        var orderedInstallments = installments.OrderBy(item => item.InstallmentNumber).ToArray();
        var netPendingAmount = isCredit ? sale.TotalAmount - sale.AmountReceived.GetValueOrDefault() : 0m;
        if (isCredit && (orderedInstallments.Length == 0 || netPendingAmount <= 0m ||
            decimal.Round(orderedInstallments.Sum(item => item.InstallmentAmount), 2, MidpointRounding.AwayFromZero) !=
            decimal.Round(netPendingAmount, 2, MidpointRounding.AwayFromZero)))
            throw new InvalidOperationException("El cronograma de cuotas no coincide con el saldo pendiente de la venta; no se generó el comprobante SUNAT.");

        var companyDesign = await db.CompanyDocumentDesigns.AsNoTracking()
            .Where(x => x.CompanyId == sale.CompanyId &&
                (sale.CpeType == "01" ? x.IsActiveForInvoice : x.IsActiveForReceipt))
            .Select(x => new
            {
                TemplateJson = sale.CpeType == "01" ? x.InvoiceTemplateJson : x.ReceiptTemplateJson,
                x.Version
            })
            .FirstOrDefaultAsync();
        var savedPrintTemplate = await db.DocumentPrintTemplates.AsNoTracking()
            .Where(x => x.CompanyId == sale.CompanyId && x.DocumentType == sale.CpeType)
            .Select(x => new { x.TemplateJson, x.Version })
            .FirstOrDefaultAsync();
        var printTemplateJson = companyDesign?.TemplateJson ?? savedPrintTemplate?.TemplateJson ??
            DocumentPrintTemplateService.GetDefaultTemplateJson(sale.CpeType);
        var printTemplateVersion = companyDesign?.Version ?? savedPrintTemplate?.Version ?? 0;

        var snapshot = JsonSerializer.Serialize(new
        {
            schema = "omnistock-sunat-sale-v1",
            printTemplateJson,
            printTemplateVersion,
            issueDate = issueLocal.ToString("yyyy-MM-dd"),
            issueTime = issueLocal.ToString("HH:mm:ss"),
            documentType = sale.CpeType,
            operationType = "0101",
            currency = "PEN",
            paymentTerms = new
            {
                type = isCredit ? "Credito" : "Contado",
                netPendingAmount,
                installments = orderedInstallments.Select(item => new
                {
                    number = item.InstallmentNumber,
                    amount = item.InstallmentAmount,
                    dueDate = item.DueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                }).ToArray()
            },
            issuer = new { ruc = issuerRuc, businessName = company.BusinessName.Trim(), address = settings?.FiscalAddress ?? string.Empty },
            buyer = new
            {
                documentType = sale.BuyerDocumentType,
                documentNumber = sale.BuyerDocumentNumber,
                name = sale.CustomerName ?? "Público general",
                address = sale.BuyerAddress
            },
            taxableBase = sale.SaleDetails.Sum(d => d.SubTotal),
            igvRate = sale.SaleDetails.FirstOrDefault()?.IgvRate ?? 18m,
            igvAmount = sale.SaleDetails.Sum(d => d.IgvAmount),
            total = sale.TotalAmount,
            items = sale.SaleDetails.Select(d => new
            {
                articleId = d.ArticleId,
                description = d.ArticleNameSnapshot ?? $"Artículo {d.ArticleId}",
                code = d.ArticleCodeSnapshot ?? d.ArticleId.ToString(CultureInfo.InvariantCulture),
                unit = d.MeasurementUnitSnapshot ?? "Unidad",
                quantity = d.Quantity,
                unitPriceBeforeTax = d.UnitPrice,
                taxableBase = d.SubTotal,
                igvRate = d.IgvRate,
                igvAmount = d.IgvAmount,
                total = d.TotalWithTax
            }).ToArray()
        });

        db.SunatElectronicDocuments.Add(new SunatElectronicDocument
        {
            CompanyId = sale.CompanyId,
            SaleId = sale.Id,
            DocumentType = sale.CpeType,
            Series = sale.CpeType == SunatCpeTypes.Invoice
                ? settings?.InvoiceSeries ?? "F001"
                : settings?.ReceiptSeries ?? "B001",
            Number = 0,
            Status = settings?.IsEnabled == true
                ? SunatCpeStatuses.Queued
                : SunatCpeStatuses.WaitingConfiguration,
            SnapshotJson = snapshot,
            CreatedAtUtc = DateTime.UtcNow
        });
    }

}