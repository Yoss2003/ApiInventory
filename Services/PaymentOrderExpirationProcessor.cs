using InventoryAPI.Data;
using InventoryAPI.Models.Payments;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

/// <summary>
/// Busca órdenes vencidas que ya pueden cerrarse y delega la transición atómica
/// al servicio de reservas. Los intentos enviados o ambiguos nunca se liberan aquí.
/// </summary>
public sealed class PaymentOrderExpirationProcessor(
    AppDbContext db,
    IInventoryReservationService reservations)
{
    private const int BatchSize = 100;

    public async Task<PaymentOrderExpirationBatchResult> ProcessBatchAsync(
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;

        // Se excluyen los intentos que podrían haber llegado al proveedor. La misma
        // condición se vuelve a validar dentro de ReleaseAsync, después del bloqueo
        // de PaymentOrder, para cerrar la ventana de carrera con el despacho.
        var candidates = await db.PaymentOrders
            .AsNoTracking()
            .Where(order =>
                order.Status == PaymentOrderStatus.AwaitingPayment &&
                order.ExpiresAtUtc.HasValue &&
                order.ExpiresAtUtc.Value <= now &&
                !db.PaymentAttempts.Any(attempt =>
                    attempt.PaymentOrderId == order.Id &&
                    attempt.CompanyId == order.CompanyId &&
                    attempt.Status != PaymentAttemptStatus.Created &&
                    attempt.Status != PaymentAttemptStatus.Rejected &&
                    attempt.Status != PaymentAttemptStatus.Expired &&
                    attempt.Status != PaymentAttemptStatus.Cancelled))
            .OrderBy(order => order.ExpiresAtUtc)
            .ThenBy(order => order.Id)
            .Take(BatchSize)
            .Select(order => new ExpiredPaymentOrderCandidate(order.Id, order.CompanyId))
            .ToListAsync(cancellationToken);

        var released = 0;
        var deferred = 0;
        var failed = 0;

        foreach (var candidate in candidates)
        {
            var result = await reservations.ReleaseAsync(
                candidate.PaymentOrderId,
                candidate.CompanyId,
                PaymentOrderStatus.Expired,
                cancellationToken);

            switch (result.Status)
            {
                case ServiceStatus.Ok:
                case ServiceStatus.NoContent:
                    released++;
                    break;

                // Una transición concurrente o una orden que dejó de estar disponible
                // no debe detener el resto del lote.
                case ServiceStatus.Conflict:
                case ServiceStatus.NotFound:
                    deferred++;
                    break;

                default:
                    failed++;
                    break;
            }
        }

        return new PaymentOrderExpirationBatchResult(
            candidates.Count,
            released,
            deferred,
            failed);
    }

    private sealed record ExpiredPaymentOrderCandidate(int PaymentOrderId, int CompanyId);
}

public sealed record PaymentOrderExpirationBatchResult(
    int ExaminedCount,
    int ReleasedCount,
    int DeferredCount,
    int FailedCount);
