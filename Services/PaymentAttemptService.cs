using System.Text.Json;
using InventoryAPI.Data;
using InventoryAPI.Models.Payments;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace InventoryAPI.Services;

/// <summary>
/// Prepara intentos locales de pago. Created significa que todavía no se ha enviado
/// ninguna solicitud al proveedor. La futura integración debe persistir Pending antes
/// de realizar cualquier llamada externa para que un timeout nunca habilite un duplicado.
/// </summary>
public sealed class PaymentAttemptService(
    AppDbContext db,
    IPessimisticLockRepository locks,
    IPaymentCredentialProtector credentialProtector,
    IConfiguration configuration) : IPaymentAttemptService
{
    private static readonly HashSet<string> RetryableTerminalStatuses = new(StringComparer.Ordinal)
    {
        PaymentAttemptStatus.Rejected,
        PaymentAttemptStatus.Expired,
        PaymentAttemptStatus.Cancelled
    };

    public async Task<ServiceResult> CreateAsync(
        Guid paymentOrderPublicId,
        int companyId,
        int userId,
        bool isDeveloper,
        CreatePaymentAttemptRequest request)
    {
        if (paymentOrderPublicId == Guid.Empty || companyId <= 0 || userId <= 0 || request is null)
            return ServiceResult.BadRequest("La referencia de la orden, empresa, usuario y solicitud son obligatorios.");

        if (request.OperationKey == Guid.Empty)
            return ServiceResult.BadRequest("La clave de operación del intento es obligatoria.");

        if (request.Environment is not (PaymentProviderEnvironment.Sandbox or PaymentProviderEnvironment.Production))
            return ServiceResult.BadRequest("El ambiente debe ser Sandbox o Production.");

        await using var transaction = await db.Database.BeginTransactionAsync();

        var orderId = await db.PaymentOrders.AsNoTracking()
            .Where(x => x.PublicId == paymentOrderPublicId && x.CompanyId == companyId)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync();
        if (!orderId.HasValue)
            return ServiceResult.NotFound("Orden de pago no encontrada.");

        var order = await locks.LockPaymentOrderAsync(orderId.Value, companyId);
        if (order is null)
            return ServiceResult.NotFound("Orden de pago no encontrada.");

        if (!isDeveloper && order.CreatedByUserId != userId)
            return ServiceResult.Forbid();

        // La idempotencia se resuelve antes de validar vencimientos o configuración actual:
        // un reintento HTTP nunca debe crear un segundo intento por haber cambiado el contexto.
        var existing = await db.PaymentAttempts.AsNoTracking()
            .SingleOrDefaultAsync(x =>
                x.CompanyId == companyId &&
                x.IdempotencyKey == request.OperationKey);
        if (existing is not null)
        {
            var existingAccount = await db.CompanyPaymentAccounts.AsNoTracking()
                .SingleOrDefaultAsync(x =>
                    x.Id == existing.CompanyPaymentAccountId &&
                    x.CompanyId == companyId);

            if (existing.PaymentOrderId != order.Id ||
                existing.ProviderCode != PaymentProviderCodes.Izipay ||
                existingAccount is null ||
                existingAccount.ProviderCode != PaymentProviderCodes.Izipay ||
                existingAccount.Environment != request.Environment ||
                existing.Amount != order.Amount ||
                existing.Currency != order.Currency)
            {
                return ServiceResult.Conflict(
                    "La clave de operación ya fue utilizada por otro intento o con datos diferentes.");
            }

            return ServiceResult.Ok(ToCreateResponse(existing, existingAccount.Environment, order, reused: true));
        }

        if (request.Environment == PaymentProviderEnvironment.Production &&
            !configuration.GetValue<bool>("Payments:AllowProductionAttempts"))
        {
            return ServiceResult.Conflict(
                "Los intentos de producción están deshabilitados en el backend. Utiliza Sandbox hasta completar la habilitación operativa.");
        }

        var now = DateTime.UtcNow;
        if (order.Status != PaymentOrderStatus.AwaitingPayment ||
            order.SaleId.HasValue ||
            order.PaidAtUtc.HasValue)
        {
            return ServiceResult.Conflict("La orden no está disponible para iniciar un nuevo intento de cobro.");
        }

        if (!order.ExpiresAtUtc.HasValue || order.ExpiresAtUtc.Value <= now)
            return ServiceResult.Conflict("La ventana interna de la orden venció. No se puede preparar otro intento.");

        var reservations = await db.InventoryReservations.AsNoTracking()
            .Where(x => x.PaymentOrderId == order.Id && x.CompanyId == companyId)
            .Select(x => new { x.Status, x.ExpiresAtUtc })
            .ToListAsync();

        if (reservations.Count == 0 ||
            reservations.Any(x => x.Status != InventoryReservationStatus.Active || x.ExpiresAtUtc <= now))
        {
            return ServiceResult.Conflict(
                "La orden no conserva todas sus reservas de inventario activas.");
        }

        var priorStatuses = await db.PaymentAttempts.AsNoTracking()
            .Where(x => x.PaymentOrderId == order.Id && x.CompanyId == companyId)
            .Select(x => x.Status)
            .ToListAsync();

        if (priorStatuses.Any(status => !RetryableTerminalStatuses.Contains(status)))
        {
            return ServiceResult.Conflict(
                "Ya existe un intento pendiente, preparado, aprobado o de resultado no reconciliado. No se puede iniciar otro cobro.");
        }

        var account = await db.CompanyPaymentAccounts.AsNoTracking()
            .SingleOrDefaultAsync(x =>
                x.CompanyId == companyId &&
                x.ProviderCode == PaymentProviderCodes.Izipay &&
                x.Environment == request.Environment);

        if (account is null ||
            account.Status != CompanyPaymentAccountStatus.Active ||
            string.IsNullOrWhiteSpace(account.MerchantCode) ||
            string.IsNullOrWhiteSpace(account.ProtectedCredentials))
        {
            return ServiceResult.Conflict(
                $"La empresa no tiene una afiliación Izipay activa y completa para el ambiente {request.Environment}.");
        }

        // IsProtected solo comprueba el formato del envelope. Unprotect autentica el
        // ciphertext y su AAD (empresa, proveedor, ambiente y comercio) antes de permitir
        // preparar el intento. El contenido nunca se devuelve ni se registra.
        try
        {
            var credentialsJson = credentialProtector.Unprotect(
                account.ProtectedCredentials,
                new PaymentCredentialProtectionContext(
                    companyId,
                    account.ProviderCode,
                    account.Environment,
                    account.MerchantCode));

            using var credentialsDocument = JsonDocument.Parse(credentialsJson);
            if (credentialsDocument.RootElement.ValueKind != JsonValueKind.Object)
                return ServiceResult.ServiceUnavailable(
                    "Las credenciales Izipay almacenadas no tienen un formato de objeto válido. Vuelve a configurar la afiliación.");
        }
        catch (PaymentCredentialProtectionException)
        {
            return ServiceResult.ServiceUnavailable(
                "No se pudieron autenticar las credenciales Izipay. Verifica el keyring del backend y la configuración de la afiliación.");
        }
        catch (JsonException)
        {
            return ServiceResult.ServiceUnavailable(
                "Las credenciales Izipay protegidas no contienen un objeto JSON válido.");
        }

        var lastAttemptNumber = await db.PaymentAttempts
            .Where(x => x.PaymentOrderId == order.Id && x.CompanyId == companyId)
            .Select(x => (int?)x.AttemptNumber)
            .MaxAsync() ?? 0;

        var attempt = new PaymentAttempt
        {
            PaymentOrderId = order.Id,
            CompanyId = companyId,
            CompanyPaymentAccountId = account.Id,
            ProviderCode = PaymentProviderCodes.Izipay,
            AttemptNumber = checked(lastAttemptNumber + 1),
            IdempotencyKey = request.OperationKey,
            Status = PaymentAttemptStatus.Created,
            Amount = order.Amount,
            Currency = order.Currency,
            CreatedAtUtc = now
        };

        db.PaymentAttempts.Add(attempt);
        try
        {
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync();
            db.ChangeTracker.Clear();

            var competingAttempt = await db.PaymentAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x =>
                    x.CompanyId == companyId &&
                    x.IdempotencyKey == request.OperationKey);
            if (competingAttempt is not null)
            {
                return ServiceResult.Conflict(
                    "La clave de operación se utilizó simultáneamente en otra solicitud. Consulta el intento existente antes de continuar.");
            }

            return ServiceResult.Conflict(
                "El intento no pudo registrarse por un cambio concurrente. Consulta el estado de la orden antes de reintentar.");
        }

        return ServiceResult.Created(ToCreateResponse(attempt, account.Environment, order, reused: false));
    }

    public async Task<ServiceResult> GetAsync(
        Guid paymentOrderPublicId,
        int attemptId,
        int companyId,
        int userId,
        bool isDeveloper)
    {
        if (paymentOrderPublicId == Guid.Empty || attemptId <= 0 || companyId <= 0 || userId <= 0)
            return ServiceResult.BadRequest("La referencia de la orden o del intento no es válida.");

        var order = await db.PaymentOrders.AsNoTracking()
            .SingleOrDefaultAsync(x => x.PublicId == paymentOrderPublicId && x.CompanyId == companyId);
        if (order is null)
            return ServiceResult.NotFound("Orden de pago no encontrada.");

        if (!isDeveloper && order.CreatedByUserId != userId)
            return ServiceResult.Forbid();

        var result = await (
            from paymentAttempt in db.PaymentAttempts.AsNoTracking()
            join account in db.CompanyPaymentAccounts.AsNoTracking()
                on paymentAttempt.CompanyPaymentAccountId equals account.Id
            where paymentAttempt.Id == attemptId &&
                paymentAttempt.PaymentOrderId == order.Id &&
                paymentAttempt.CompanyId == companyId &&
                account.CompanyId == companyId
            select new { Attempt = paymentAttempt, account.Environment }
        ).SingleOrDefaultAsync();

        if (result is null)
            return ServiceResult.NotFound("Intento de pago no encontrado.");

        var attempt = result.Attempt;
        return ServiceResult.Ok(new PaymentAttemptReadResponse(
            attempt.Id,
            attempt.AttemptNumber,
            attempt.ProviderCode,
            result.Environment,
            attempt.Amount,
            attempt.Currency,
            attempt.Status,
            attempt.CreatedAtUtc,
            attempt.ExpiresAtUtc,
            attempt.CompletedAtUtc,
            order.ExpiresAtUtc));
    }

    private static PaymentAttemptCreateResponse ToCreateResponse(
        PaymentAttempt attempt,
        string environment,
        PaymentOrder order,
        bool reused) =>
        new(
            attempt.Id,
            attempt.AttemptNumber,
            attempt.ProviderCode,
            environment,
            attempt.Amount,
            attempt.Currency,
            attempt.Status,
            attempt.CreatedAtUtc,
            order.ExpiresAtUtc,
            reused);
}
