using System.Text.Json;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.Payments;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace InventoryAPI.Services;

/// <summary>
/// Provider-neutral settlement boundary. Call only after an adapter has authenticated the
/// provider notification and reconciled the transaction. This service never trusts browser callbacks.
/// </summary>
public sealed class PaymentOrderSettlementService(
    AppDbContext db,
    IPessimisticLockRepository locks,
    IInventoryReservationService inventoryReservations) : IPaymentOrderSettlementService
{
    private static readonly JsonSerializerOptions SnapshotJsonOptions =
        new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> TerminalNonApprovedAttemptStatuses =
    [
        PaymentAttemptStatus.Rejected,
        PaymentAttemptStatus.Expired,
        PaymentAttemptStatus.Cancelled
    ];

    public async Task<ServiceResult> SettleVerifiedApprovalAsync(
        int companyId,
        VerifiedPaymentApproval approval,
        CancellationToken cancellationToken = default)
    {
        if (companyId <= 0 || approval is null || approval.AttemptId <= 0 ||
            string.IsNullOrWhiteSpace(approval.MerchantCode) ||
            approval.MerchantCode.Length > 100 ||
            string.IsNullOrWhiteSpace(approval.ExternalReference) ||
            approval.ExternalReference.Length > 120 ||
            string.IsNullOrWhiteSpace(approval.ExternalTransactionId) ||
            approval.ExternalTransactionId.Length > 120 ||
            string.IsNullOrWhiteSpace(approval.ProviderStatus) ||
            approval.ProviderStatus.Length > 64 ||
            approval.Amount <= 0 ||
            decimal.Round(approval.Amount, 2) != approval.Amount ||
            string.IsNullOrWhiteSpace(approval.Currency) ||
            approval.Currency.Length != 3)
        {
            return ServiceResult.BadRequest("La evidencia normalizada de aprobación no es válida.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var attemptReference = await db.PaymentAttempts.AsNoTracking()
            .Where(x => x.Id == approval.AttemptId && x.CompanyId == companyId)
            .Select(x => new { x.Id, x.PaymentOrderId })
            .SingleOrDefaultAsync(cancellationToken);
        if (attemptReference is null)
            return ServiceResult.NotFound("Intento de pago no encontrado.");

        // Lock order first. Every settlement path then acquires article locks in ascending order.
        var order = await locks.LockPaymentOrderAsync(attemptReference.PaymentOrderId, companyId);
        if (order is null)
            return ServiceResult.NotFound("Orden de pago no encontrada.");

        var attempt = await db.PaymentAttempts.SingleOrDefaultAsync(x =>
            x.Id == attemptReference.Id &&
            x.PaymentOrderId == order.Id &&
            x.CompanyId == companyId,
            cancellationToken);
        if (attempt is null)
            return ServiceResult.NotFound("Intento de pago no encontrado.");

        var account = await db.CompanyPaymentAccounts.AsNoTracking()
            .SingleOrDefaultAsync(x =>
                x.Id == attempt.CompanyPaymentAccountId &&
                x.CompanyId == companyId &&
                x.ProviderCode == attempt.ProviderCode,
                cancellationToken);

        if (account is null ||
            !string.Equals(account.MerchantCode, approval.MerchantCode, StringComparison.Ordinal))
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "La aprobación autenticada no corresponde al comercio asociado al intento.",
                approval, storeExternalIdentifiers: false, cancellationToken);
        }

        var duplicateExternalIdentity = await db.PaymentAttempts.AsNoTracking()
            .AnyAsync(x =>
                x.Id != attempt.Id &&
                x.ProviderCode == attempt.ProviderCode &&
                (x.ExternalTransactionId == approval.ExternalTransactionId ||
                 x.ExternalReference == approval.ExternalReference),
                cancellationToken);

        if (duplicateExternalIdentity)
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "La referencia o transacción externa ya está asociada a otro intento.",
                approval, storeExternalIdentifiers: false, cancellationToken);
        }

        if (attempt.Status == PaymentAttemptStatus.Approved &&
            order.Status == PaymentOrderStatus.Paid &&
            order.SaleId.HasValue &&
            attempt.ExternalTransactionId == approval.ExternalTransactionId &&
            attempt.ExternalReference == approval.ExternalReference &&
            attempt.Amount == approval.Amount &&
            string.Equals(attempt.Currency, approval.Currency, StringComparison.OrdinalIgnoreCase))
        {
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult.Ok(new PaymentOrderSettlementResponse(
                order.Id, attempt.Id, order.SaleId.Value,
                order.PaidAtUtc ?? attempt.CompletedAtUtc ?? DateTime.UtcNow,
                Reused: true));
        }

        if (attempt.Status != PaymentAttemptStatus.Pending)
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "La aprobación llegó para un intento que no figura como enviado y pendiente. Requiere conciliación manual.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        if (attempt.Amount != order.Amount ||
            approval.Amount != order.Amount ||
            !string.Equals(attempt.Currency, order.Currency, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(approval.Currency, order.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "El importe o la moneda confirmados no coinciden con la orden y el intento persistidos.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        var settlementTime = DateTime.UtcNow;
        if (order.Status != PaymentOrderStatus.AwaitingPayment ||
            order.SaleId.HasValue ||
            order.PaidAtUtc.HasValue)
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "La orden ya no está en un estado que permita materializar una nueva venta.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        if (!order.ExpiresAtUtc.HasValue || order.ExpiresAtUtc.Value <= settlementTime)
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "La ventana interna de reserva de la orden venció antes de la liquidación. El pago requiere conciliación manual.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        var otherAttempts = await db.PaymentAttempts.AsNoTracking()
            .Where(x => x.PaymentOrderId == order.Id &&
                x.CompanyId == companyId &&
                x.Id != attempt.Id)
            .Select(x => x.Status)
            .ToListAsync(cancellationToken);

        if (otherAttempts.Any(status => !TerminalNonApprovedAttemptStatuses.Contains(status)))
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "La orden conserva otro intento no terminal. No se puede contabilizar el cobro hasta reconciliar todos los intentos.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        PaymentOrderSaleSnapshot? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<PaymentOrderSaleSnapshot>(
                order.SaleSnapshotJson, SnapshotJsonOptions);
        }
        catch (JsonException)
        {
            snapshot = null;
        }

        var items = await db.PaymentOrderItems.AsNoTracking()
            .Where(x => x.PaymentOrderId == order.Id && x.CompanyId == companyId)
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);

        if (!IsValidSnapshot(order, snapshot, items, companyId))
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "El snapshot de venta no coincide con las líneas persistidas de la orden. No se modificó el inventario.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        var reservations = await db.InventoryReservations
            .Where(x => x.PaymentOrderId == order.Id && x.CompanyId == companyId)
            .OrderBy(x => x.ArticleId)
            .ThenBy(x => x.ArticleDetailId)
            .ToListAsync(cancellationToken);

        if (reservations.Count == 0 ||
            reservations.Any(x => x.Status != InventoryReservationStatus.Active ||
                x.ExpiresAtUtc <= settlementTime))
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "La orden no conserva todas sus reservas activas y vigentes. El pago requiere conciliación y no se registró la venta.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        var item = items[0];
        var reservationWarehouseIds = reservations.Select(x => x.WarehouseId).Distinct().ToArray();
        if (reservationWarehouseIds.Length != 1)
            return await MarkReviewAsync(transaction, order, attempt,
                "Las reservas no apuntan a un único almacén. El pago requiere conciliación y no se registró la venta.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        var reservedWarehouseId = reservationWarehouseIds[0];
        var article = await locks.LockArticleAsync(item.ArticleId, companyId);
        var isMasterInventory = article is null ? null : await db.Inventories.AsNoTracking()
            .Where(x => x.Id == article.InventoryId && x.CompanyId == companyId)
            .Select(x => (bool?)x.IsMaster)
            .SingleOrDefaultAsync(cancellationToken);
        if (article is null ||
            !isMasterInventory.HasValue ||
            (!isMasterInventory.Value && !reservedWarehouseId.HasValue) ||
            (isMasterInventory.Value && reservedWarehouseId.HasValue) ||
            !article.IsActive ||
            !string.Equals(article.Tracking.ToString(), item.TrackingModeSnapshot, StringComparison.OrdinalIgnoreCase) ||
            article.Stock < item.Quantity)
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "El artículo reservado ya no cumple las condiciones para completar la venta.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        if (!await ValidateReservationShapeAsync(
            item, snapshot!, article.Tracking, reservations, cancellationToken))
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "Las reservas no coinciden con la cantidad o las series registradas en el snapshot.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        if (await db.SaleOperations.AnyAsync(
            x => x.OperationKey == order.IdempotencyKey,
            cancellationToken))
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "La clave de operación ya está asociada a otra venta. Se requiere conciliación.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        if (!await ValidateBenefitSnapshotAsync(snapshot!, companyId, cancellationToken))
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                "El snapshot del beneficio aplicado no es consistente con el cliente y la empresa.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        var salesMode = await db.SalesModes
            .Where(x => x.SalesModeName == "Venta mostrador")
            .OrderBy(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (salesMode is null)
        {
            salesMode = new SalesMode { SalesModeName = "Venta mostrador" };
            db.SalesModes.Add(salesMode);
            await db.SaveChangesAsync(cancellationToken);
        }

        var paidAt = DateTime.UtcNow;
        var sale = new Sale
        {
            UserId = snapshot!.UserId,
            CompanyId = companyId,
            SaleDate = paidAt,
            PaymentType = PaymentType.IzipayQr,
            SalesModeId = salesMode.Id,
            CustomerName = order.CustomerName,
            CustomerId = order.CustomerId,
            TotalAmount = order.Amount,
            Notes = order.Notes,
            AmountReceived = order.Amount,
            ChangeGiven = 0m,
            SaleDetails = items.Select(x => new SaleDetail
            {
                ArticleId = x.ArticleId,
                CompanyId = companyId,
                Quantity = x.Quantity,
                UnitPrice = x.UnitPrice,
                SubTotal = x.LineTotal
            }).ToList()
        };

        var stockResult = await WarehouseSaleStockWriter.ApplyDeltaAsync(db, article, -item.Quantity, reservedWarehouseId, cancellationToken);
        if (!stockResult.Success)
        {
            return await MarkReviewAsync(
                transaction, order, attempt,
                stockResult.Error ?? "El almacén no dispone del saldo reservado para completar la venta.",
                approval, storeExternalIdentifiers: true, cancellationToken);
        }

        attempt.Status = PaymentAttemptStatus.Approved;
        attempt.ExternalReference = approval.ExternalReference;
        attempt.ExternalTransactionId = approval.ExternalTransactionId;
        attempt.ProviderStatus = approval.ProviderStatus;
        attempt.CompletedAtUtc = paidAt;

        db.Sales.Add(sale);

        try
        {
            // First save obtains the SaleId while all writes remain inside the same transaction.
            await db.SaveChangesAsync(cancellationToken);

            var employeeId = await db.Employees
                .Where(x => x.CompanyId == companyId && x.UserId == snapshot.UserId)
                .Select(x => (int?)x.Id)
                .FirstOrDefaultAsync(cancellationToken);

            foreach (var detail in sale.SaleDetails)
            {
                db.Movements.Add(new Movement
                {
                    ArticleId = detail.ArticleId,
                    CompanyId = companyId,
                    WarehouseId = stockResult.WarehouseId,
                    EmployeeId = employeeId,
                    ActionId = 2,
                    MovementDate = paidAt,
                    Amount = detail.Quantity,
                    Recipient = sale.CustomerName,
                    PaymentMethod = PaymentType.IzipayQr.ToString(),
                    SalePrice = detail.UnitPrice,
                    Observation = sale.Notes,
                    DocumentNumber = $"VENTA-{sale.Id}"
                });
            }

            if (!string.IsNullOrWhiteSpace(snapshot.BenefitName))
            {
                db.SaleCustomerBenefitUsages.Add(new SaleCustomerBenefitUsage
                {
                    SaleId = sale.Id,
                    CustomerId = snapshot.CustomerId!.Value,
                    CustomerBenefitId = snapshot.CustomerBenefitId,
                    CompanyId = companyId,
                    BenefitNameSnapshot = snapshot.BenefitName,
                    BenefitTypeSnapshot = snapshot.BenefitType!,
                    BenefitDescriptionSnapshot = snapshot.BenefitDescription,
                    BenefitValueSnapshot = snapshot.BenefitValue,
                    DiscountAmount = snapshot.DiscountAmount,
                    AppliedAtUtc = paidAt
                });
            }

            foreach (var detailId in snapshot.DetailIds)
            {
                db.ArticleUnitOperations.Add(new ArticleUnitOperation
                {
                    CompanyId = companyId,
                    ArticleId = item.ArticleId,
                    ArticleDetailId = detailId,
                    SaleId = sale.Id,
                    CreatedAt = paidAt
                });
            }

            db.SaleOperations.Add(new SaleOperation
            {
                OperationKey = order.IdempotencyKey,
                SaleId = sale.Id,
                CompanyId = companyId
            });

            await db.SaveChangesAsync(cancellationToken);

            // This verifies the single approved attempt and consumes the exact reservations.
            // It runs in this transaction, so stock, sale, movement and reservation are atomic.
            var consumeResult = await inventoryReservations.ConsumeAsync(
                order.Id, companyId, cancellationToken);
            if (consumeResult.Status != ServiceStatus.Ok)
            {
                await transaction.RollbackAsync(cancellationToken);
                return consumeResult;
            }

            order.SaleId = sale.Id;
            order.PaidAtUtc = paidAt;
            order.Status = PaymentOrderStatus.Paid;
            order.Version++;

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return ServiceResult.Ok(new PaymentOrderSettlementResponse(
                order.Id, attempt.Id, sale.Id, paidAt, Reused: false));
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            return ServiceResult.Conflict(
                "No se pudo materializar la venta de forma atómica. Verifica la conciliación del intento antes de cualquier reintento.");
        }
    }

    private async Task<ServiceResult> MarkReviewAsync(
        IDbContextTransaction transaction,
        PaymentOrder order,
        PaymentAttempt attempt,
        string message,
        VerifiedPaymentApproval approval,
        bool storeExternalIdentifiers,
        CancellationToken cancellationToken)
    {
        attempt.Status = PaymentAttemptStatus.ReviewRequired;
        attempt.ProviderStatus = approval.ProviderStatus;
        attempt.CompletedAtUtc ??= DateTime.UtcNow;

        if (storeExternalIdentifiers)
        {
            attempt.ExternalReference = approval.ExternalReference;
            attempt.ExternalTransactionId = approval.ExternalTransactionId;
        }

        if (order.Status == PaymentOrderStatus.AwaitingPayment)
        {
            order.Status = PaymentOrderStatus.ReviewRequired;
            order.Version++;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ServiceResult.Conflict(message);
    }

    private static bool IsValidSnapshot(
        PaymentOrder order,
        PaymentOrderSaleSnapshot? snapshot,
        IReadOnlyCollection<PaymentOrderItem> items,
        int companyId)
    {
        // The current checkout contract persists one article per order. Expand this invariant
        // deliberately when the POS introduces multi-line payment orders.
        if (snapshot is null || items.Count != 1)
            return false;

        var item = items.First();
        return snapshot.CompanyId == companyId &&
            snapshot.UserId == order.CreatedByUserId &&
            snapshot.OperationKey == order.IdempotencyKey &&
            snapshot.TotalAmount == order.Amount &&
            snapshot.ArticleId == item.ArticleId &&
            snapshot.Quantity == item.Quantity &&
            snapshot.UnitPrice == item.UnitPrice &&
            snapshot.CustomerId == order.CustomerId &&
            string.Equals(snapshot.CustomerName, order.CustomerName, StringComparison.Ordinal) &&
            string.Equals(snapshot.Notes, order.Notes, StringComparison.Ordinal) &&
            item.CompanyId == companyId &&
            item.Quantity > 0 &&
            item.UnitPrice >= 0 &&
            item.LineTotal == order.Amount &&
            item.TrackingModeSnapshot is "Standard" or "Serialized" &&
            snapshot.DetailIds is not null &&
            snapshot.DetailIds.All(x => x > 0) &&
            snapshot.DetailIds.Distinct().Count() == snapshot.DetailIds.Length;
    }

    private async Task<bool> ValidateReservationShapeAsync(
        PaymentOrderItem item,
        PaymentOrderSaleSnapshot snapshot,
        TrackingMode trackingMode,
        IReadOnlyCollection<InventoryReservation> reservations,
        CancellationToken cancellationToken)
    {
        if (reservations.Any(x => x.ArticleId != item.ArticleId || x.CompanyId != item.CompanyId))
            return false;

        if (trackingMode == TrackingMode.Standard)
        {
            return snapshot.DetailIds.Length == 0 &&
                reservations.Count == 1 &&
                reservations.Single().ArticleDetailId is null &&
                reservations.Single().Quantity == item.Quantity;
        }

        if (item.Quantity != decimal.Truncate(item.Quantity) ||
            snapshot.DetailIds.Length != (int)item.Quantity ||
            reservations.Count != snapshot.DetailIds.Length ||
            reservations.Any(x => !x.ArticleDetailId.HasValue || x.Quantity != 1m))
            return false;

        var reservationIds = reservations.Select(x => x.ArticleDetailId!.Value).ToHashSet();
        if (!reservationIds.SetEquals(snapshot.DetailIds))
            return false;

        var units = await db.Set<ArticleDetails>().AsNoTracking()
            .Where(x => x.ArticleId == item.ArticleId && snapshot.DetailIds.Contains(x.Id))
            .ToListAsync(cancellationToken);

        if (units.Count != snapshot.DetailIds.Length || units.Any(x => !x.IsActive))
            return false;

        return !await db.ArticleUnitOperations.AsNoTracking().AnyAsync(x =>
            x.ArticleId == item.ArticleId &&
            snapshot.DetailIds.Contains(x.ArticleDetailId) &&
            !x.IsReversed,
            cancellationToken);
    }

    private async Task<bool> ValidateBenefitSnapshotAsync(
        PaymentOrderSaleSnapshot snapshot,
        int companyId,
        CancellationToken cancellationToken)
    {
        var hasBenefitData =
            !string.IsNullOrWhiteSpace(snapshot.BenefitName) ||
            !string.IsNullOrWhiteSpace(snapshot.BenefitType) ||
            snapshot.CustomerBenefitId.HasValue ||
            snapshot.DiscountAmount > 0;

        if (!hasBenefitData)
            return snapshot.DiscountAmount == 0m;

        if (!snapshot.CustomerId.HasValue ||
            string.IsNullOrWhiteSpace(snapshot.BenefitName) ||
            snapshot.BenefitName.Length > 150 ||
            string.IsNullOrWhiteSpace(snapshot.BenefitType) ||
            snapshot.BenefitType.Length > 40 ||
            snapshot.DiscountAmount < 0)
            return false;

        if (!snapshot.CustomerBenefitId.HasValue)
            return true;

        return await db.CustomerBenefits.AsNoTracking().AnyAsync(x =>
            x.Id == snapshot.CustomerBenefitId.Value &&
            x.CompanyId == companyId &&
            x.CustomerId == snapshot.CustomerId.Value,
            cancellationToken);
    }
}
