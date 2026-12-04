using InventoryAPI.Data;
using InventoryAPI.Models.Payments;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

/// <summary>
/// Controls the local transition to the dispatch boundary. The provider adapter must
/// make its first network request only after this operation has committed successfully.
/// </summary>
public sealed class PaymentAttemptDispatchService(
    AppDbContext db,
    IPessimisticLockRepository locks) : IPaymentAttemptDispatchService
{
    public async Task<ServiceResult> MarkPendingForDispatchAsync(
        int companyId,
        int attemptId,
        CancellationToken cancellationToken = default)
    {
        if (companyId <= 0 || attemptId <= 0)
            return ServiceResult.BadRequest("La empresa y el intento son obligatorios.");

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var reference = await db.PaymentAttempts.AsNoTracking()
            .Where(x => x.Id == attemptId && x.CompanyId == companyId)
            .Select(x => new { x.PaymentOrderId, x.CompanyPaymentAccountId })
            .SingleOrDefaultAsync(cancellationToken);
        if (reference is null)
            return ServiceResult.NotFound("Intento de pago no encontrado.");

        // PaymentOrder is always locked before any article lock in this module.
        var order = await locks.LockPaymentOrderAsync(reference.PaymentOrderId, companyId);
        if (order is null)
            return ServiceResult.NotFound("Orden de pago no encontrada.");

        var attempt = await db.PaymentAttempts.SingleOrDefaultAsync(x =>
            x.Id == attemptId &&
            x.PaymentOrderId == order.Id &&
            x.CompanyId == companyId,
            cancellationToken);
        if (attempt is null)
            return ServiceResult.NotFound("Intento de pago no encontrado.");

        if (attempt.Status != PaymentAttemptStatus.Created)
            return ServiceResult.Conflict(
                "El intento ya no está en estado Created. No se debe volver a despachar una operación pendiente o ambigua.");

        var now = DateTime.UtcNow;
        if (order.Status != PaymentOrderStatus.AwaitingPayment ||
            order.SaleId.HasValue ||
            order.PaidAtUtc.HasValue ||
            !order.ExpiresAtUtc.HasValue ||
            order.ExpiresAtUtc.Value <= now)
        {
            return ServiceResult.Conflict("La orden ya no está disponible para iniciar el cobro.");
        }

        var reservations = await db.InventoryReservations.AsNoTracking()
            .Where(x => x.PaymentOrderId == order.Id && x.CompanyId == companyId)
            .Select(x => new { x.Status, x.ExpiresAtUtc })
            .ToListAsync(cancellationToken);

        if (reservations.Count == 0 ||
            reservations.Any(x => x.Status != InventoryReservationStatus.Active || x.ExpiresAtUtc <= now))
        {
            return ServiceResult.Conflict(
                "La orden no conserva todas sus reservas activas y vigentes. No se puede iniciar el cobro.");
        }

        var account = await db.CompanyPaymentAccounts.AsNoTracking()
            .SingleOrDefaultAsync(x =>
                x.Id == reference.CompanyPaymentAccountId &&
                x.CompanyId == companyId &&
                x.ProviderCode == attempt.ProviderCode,
                cancellationToken);

        if (account is null ||
            account.Status != CompanyPaymentAccountStatus.Active ||
            string.IsNullOrWhiteSpace(account.MerchantCode) ||
            string.IsNullOrWhiteSpace(account.ProtectedCredentials))
        {
            return ServiceResult.Conflict("La afiliación asociada al intento ya no está activa o completa.");
        }

        if (attempt.ExternalReference is not null ||
            attempt.ExternalTransactionId is not null ||
            attempt.ProviderResponseJson is not null)
        {
            return ServiceResult.Conflict(
                "Un intento Created no puede contener datos de una operación externa. Requiere revisión.");
        }

        var otherAttempts = await db.PaymentAttempts.AsNoTracking()
            .Where(x => x.PaymentOrderId == order.Id &&
                x.CompanyId == companyId &&
                x.Id != attempt.Id)
            .Select(x => x.Status)
            .ToListAsync(cancellationToken);

        if (otherAttempts.Any(status => status is not (
            PaymentAttemptStatus.Rejected or
            PaymentAttemptStatus.Expired or
            PaymentAttemptStatus.Cancelled)))
        {
            return ServiceResult.Conflict(
                "La orden conserva otro intento sin reconciliar. No se puede despachar un segundo cobro.");
        }

        // Commit Pending before any provider request. A later timeout must be reconciled,
        // never reset to Created and automatically retried.
        attempt.Status = PaymentAttemptStatus.Pending;
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        return ServiceResult.Ok(new PaymentAttemptDispatchResponse(
            attempt.Id,
            attempt.AttemptNumber,
            attempt.ProviderCode,
            account.Environment,
            attempt.Amount,
            attempt.Currency,
            attempt.Status));
    }
}
