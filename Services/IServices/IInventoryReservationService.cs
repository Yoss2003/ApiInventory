using InventoryAPI.Services;

namespace InventoryAPI.Services.IServices;

/// <summary>
/// Identifica las unidades serializadas concretas que se desean reservar para una orden.
/// Para artículos no serializados no se envían selecciones de unidades.
/// </summary>
public sealed record SerializedReservationSelection(
    int ArticleId,
    IReadOnlyCollection<int> ArticleDetailIds);

public interface IInventoryReservationService
{
    /// <summary>
    /// Reserva las líneas persistidas de una PaymentOrder. La operación es idempotente
    /// y debe ejecutarse antes de solicitar el cobro al proveedor.
    /// </summary>
    Task<ServiceResult> ReserveAsync(
        int paymentOrderId,
        int companyId,
        int userId,
        bool isDeveloper,
        DateTime expiresAtUtc,
        IReadOnlyCollection<SerializedReservationSelection>? serializedUnits = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Libera las reservas únicamente cuando la orden puede cerrarse y todos sus intentos
    /// de cobro están en un estado terminal no aprobado.
    /// </summary>
    Task<ServiceResult> ReleaseAsync(
        int paymentOrderId,
        int companyId,
        string terminalOrderStatus,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Consume las reservas dentro de la misma transacción que materializa la venta.
    /// No modifica Article.Stock ni crea movimientos: esa responsabilidad pertenece
    /// al proceso de materialización de la venta.
    /// </summary>
    Task<ServiceResult> ConsumeAsync(
        int paymentOrderId,
        int companyId,
        CancellationToken cancellationToken = default);

    Task<decimal?> GetAvailableQuantityAsync(
        int articleId,
        int companyId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<int>> GetActiveReservedUnitIdsAsync(
        int articleId,
        int companyId,
        CancellationToken cancellationToken = default);
}