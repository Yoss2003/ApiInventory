using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.Payments;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace InventoryAPI.Services;

/// <summary>
/// Gestiona compromisos temporales de inventario asociados a órdenes de pago.
/// El stock físico no cambia al reservar: las reservas activas se descuentan del disponible.
/// </summary>
public sealed class InventoryReservationService(
    AppDbContext db,
    IPessimisticLockRepository locks,
    IInventoryScopeService inventoryScope) : IInventoryReservationService
{
    private sealed record ReservationPlan(int ArticleId, decimal Quantity, int? ArticleDetailId);

    public async Task<ServiceResult> ReserveAsync(
        int paymentOrderId,
        int companyId,
        int userId,
        bool isDeveloper,
        DateTime expiresAtUtc,
        IReadOnlyCollection<SerializedReservationSelection>? serializedUnits = null,
        CancellationToken cancellationToken = default)
    {
        if (paymentOrderId <= 0 || companyId <= 0 || userId <= 0)
            return ServiceResult.BadRequest("La orden, empresa y usuario son obligatorios.");
        if (expiresAtUtc.Kind != DateTimeKind.Utc || expiresAtUtc <= DateTime.UtcNow)
            return ServiceResult.BadRequest("La fecha de vencimiento debe ser futura y estar expresada en UTC.");

        await using var transaction = await BeginOwnedTransactionAsync(cancellationToken);
        var order = await locks.LockPaymentOrderAsync(paymentOrderId, companyId);
        if (order is null)
            return ServiceResult.NotFound("Orden de pago no encontrada.");
        if (!isDeveloper && order.CreatedByUserId != userId)
            return ServiceResult.Forbid();

        var items = await db.PaymentOrderItems.AsNoTracking()
            .Where(x => x.PaymentOrderId == paymentOrderId)
            .OrderBy(x => x.ArticleId)
            .ToListAsync(cancellationToken);

        if (items.Count == 0 || items.Any(x => x.CompanyId != companyId))
            return ServiceResult.Conflict("La orden no contiene líneas válidas para esta empresa.");

        if (!TryBuildPlans(items, serializedUnits, out var plans, out var planError))
            return ServiceResult.BadRequest(planError!);

        var existing = await db.InventoryReservations
            .Where(x => x.PaymentOrderId == paymentOrderId && x.CompanyId == companyId)
            .ToListAsync(cancellationToken);

        if (existing.Count > 0)
        {
            var isExactRetry = order.Status == PaymentOrderStatus.AwaitingPayment &&
                existing.Count == plans.Count &&
                existing.All(x => x.Status == InventoryReservationStatus.Active) &&
                plans.All(plan => existing.Any(row =>
                    row.ArticleId == plan.ArticleId &&
                    row.ArticleDetailId == plan.ArticleDetailId &&
                    row.Quantity == plan.Quantity &&
                    row.Status == InventoryReservationStatus.Active));

            if (isExactRetry)
                return ServiceResult.Ok(new
                {
                    paymentOrderId,
                    reused = true,
                    reservationCount = existing.Count,
                    expiresAtUtc = order.ExpiresAtUtc
                });

            return ServiceResult.Conflict("La orden ya tiene reservas y no puede modificarse ni recrearse.");
        }

        if (order.Status != PaymentOrderStatus.Created)
            return ServiceResult.Conflict("Solo se puede reservar inventario para una orden recién creada.");

        var writableInventories = inventoryScope.GetAccessibleInventoryIds(
            companyId, userId, isDeveloper, requireWrite: true, excludeMaster: false);

        // Todos los escritores deben adquirir los bloqueos de artículos en el mismo orden.
        var warehouseByArticle = new Dictionary<int, int?>();
        foreach (var articleId in plans.Select(x => x.ArticleId).Distinct().OrderBy(x => x))
        {
            var articlePlans = plans.Where(x => x.ArticleId == articleId).ToList();
            var article = await locks.LockArticleAsync(articleId, companyId);
            if (article is null || !article.IsActive)
                return ServiceResult.Conflict($"El artículo {articleId} no existe o está inactivo.");

            if (!await writableInventories.ContainsAsync(article.InventoryId))
                return ServiceResult.Forbid();

            var itemTrackingModes = items.Where(x => x.ArticleId == articleId)
                .Select(x => x.TrackingModeSnapshot)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (itemTrackingModes.Count != 1 ||
                !string.Equals(itemTrackingModes[0], article.Tracking.ToString(), StringComparison.OrdinalIgnoreCase))
                return ServiceResult.Conflict($"El tipo de seguimiento del artículo {articleId} cambió desde que se creó la orden.");

            var requestedQuantity = articlePlans.Sum(x => x.Quantity);
            var isMasterInventory = await db.Inventories.AsNoTracking().Where(x => x.Id == article.InventoryId && x.CompanyId == companyId)
                .Select(x => (bool?)x.IsMaster).SingleOrDefaultAsync(cancellationToken);
            if (!isMasterInventory.HasValue)
                return ServiceResult.Conflict($"No se pudo validar el inventario del artículo «{article.Name}».");

            int? warehouseId = null;
            var aggregateAvailable = article.Stock -
                await GetReservedQuantityAsync(articleId, companyId, cancellationToken);
            if (aggregateAvailable < requestedQuantity)
                return ServiceResult.Conflict($"Stock disponible insuficiente para el artículo «{article.Name}».");

            if (!isMasterInventory.Value)
            {
                warehouseId = await db.Warehouses.AsNoTracking()
                    .Where(x => x.CompanyId == companyId && x.InventoryId == article.InventoryId && x.IsDefault && x.IsActive)
                    .Select(x => (int?)x.Id).SingleOrDefaultAsync(cancellationToken);
                if (!warehouseId.HasValue)
                    return ServiceResult.Conflict($"El inventario de «{article.Name}» no tiene un almacén predeterminado activo.");

                var warehouseStock = await db.WarehouseStocks.AsNoTracking()
                    .Where(x => x.CompanyId == companyId && x.WarehouseId == warehouseId.Value && x.ArticleId == articleId)
                    .Select(x => (decimal?)x.Quantity).SingleOrDefaultAsync(cancellationToken) ?? 0m;
                var reservedInWarehouse = await db.InventoryReservations.AsNoTracking()
                    .Where(x => x.CompanyId == companyId && x.ArticleId == articleId && x.WarehouseId == warehouseId.Value && x.Status == InventoryReservationStatus.Active)
                    .SumAsync(x => (decimal?)x.Quantity, cancellationToken) ?? 0m;
                if (warehouseStock - reservedInWarehouse < requestedQuantity)
                    return ServiceResult.Conflict($"Stock disponible insuficiente en el almacén predeterminado para el artículo «{article.Name}».");

                // A reservation must be fulfillable by the same non-expired lots that
                // the sale allocator will consume after payment approval. Keep the
                // legacy aggregate-stock path only when the warehouse has no lot ledger.
                var lotCount = await db.InventoryLots.AsNoTracking()
                    .CountAsync(x => x.CompanyId == companyId &&
                        x.WarehouseId == warehouseId.Value && x.ArticleId == articleId,
                        cancellationToken);
                if (lotCount > 0)
                {
                    var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));
                    var eligibleLotQuantity = await db.InventoryLots.AsNoTracking()
                        .Where(x => x.CompanyId == companyId &&
                            x.WarehouseId == warehouseId.Value &&
                            x.ArticleId == articleId &&
                            (!x.ExpiresOn.HasValue || x.ExpiresOn.Value >= today))
                        .SumAsync(x => (decimal?)x.AvailableQuantity, cancellationToken) ?? 0m;

                    if (eligibleLotQuantity - reservedInWarehouse < requestedQuantity)
                        return ServiceResult.Conflict($"Los lotes vigentes del artículo «{article.Name}» no cubren la cantidad solicitada después de respetar las reservas.");
                }
            }

            warehouseByArticle[articleId] = warehouseId;

            if (article.Tracking == TrackingMode.Serialized)
            {
                var detailIds = articlePlans.Where(x => x.ArticleDetailId.HasValue)
                    .Select(x => x.ArticleDetailId!.Value)
                    .ToArray();

                if (detailIds.Length != articlePlans.Count || detailIds.Distinct().Count() != detailIds.Length)
                    return ServiceResult.BadRequest($"Selecciona una serie distinta por cada unidad de «{article.Name}».");

                var availableUnits = await db.Set<ArticleDetails>().CountAsync(d =>
                    d.ArticleId == articleId &&
                    d.IsActive &&
                    d.WarehouseId == warehouseId &&
                    detailIds.Contains(d.Id) &&
                    !db.ArticleUnitOperations.Any(op =>
                        op.CompanyId == companyId &&
                        op.ArticleId == articleId &&
                        op.ArticleDetailId == d.Id &&
                        !op.IsReversed) &&
                    !db.InventoryReservations.Any(r =>
                        r.CompanyId == companyId &&
                        r.ArticleId == articleId &&
                        r.ArticleDetailId == d.Id &&
                        r.Status == InventoryReservationStatus.Active),
                    cancellationToken);

                if (availableUnits != detailIds.Length)
                    return ServiceResult.Conflict($"Una o más series de «{article.Name}» ya no están disponibles.");
            }
            else if (articlePlans.Any(x => x.ArticleDetailId.HasValue))
            {
                return ServiceResult.BadRequest($"El artículo «{article.Name}» no utiliza números de serie.");
            }
        }

        var createdAt = DateTime.UtcNow;
        foreach (var plan in plans)
        {
            db.InventoryReservations.Add(new InventoryReservation
            {
                PaymentOrderId = paymentOrderId,
                CompanyId = companyId,
                ArticleId = plan.ArticleId,
                ArticleDetailId = plan.ArticleDetailId,
                WarehouseId = warehouseByArticle[plan.ArticleId],
                Quantity = plan.Quantity,
                Status = InventoryReservationStatus.Active,
                CreatedAtUtc = createdAt,
                ExpiresAtUtc = expiresAtUtc
            });
        }

        order.Status = PaymentOrderStatus.AwaitingPayment;
        order.ExpiresAtUtc = expiresAtUtc;
        order.Version++;

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        return ServiceResult.Created(new
        {
            paymentOrderId,
            reused = false,
            reservationCount = plans.Count,
            expiresAtUtc
        });
    }

    public async Task<ServiceResult> ReleaseAsync(
        int paymentOrderId,
        int companyId,
        string terminalOrderStatus,
        CancellationToken cancellationToken = default)
    {
        if (paymentOrderId <= 0 || companyId <= 0)
            return ServiceResult.BadRequest("La orden y la empresa son obligatorias.");

        if (terminalOrderStatus is not (PaymentOrderStatus.Failed or PaymentOrderStatus.Expired or PaymentOrderStatus.Cancelled))
            return ServiceResult.BadRequest("El estado de liberación debe ser Failed, Expired o Cancelled.");

        await using var transaction = await BeginOwnedTransactionAsync(cancellationToken);
        var order = await locks.LockPaymentOrderAsync(paymentOrderId, companyId);
        if (order is null)
            return ServiceResult.NotFound("Orden de pago no encontrada.");

        var reservations = await db.InventoryReservations
            .Where(x => x.PaymentOrderId == paymentOrderId && x.CompanyId == companyId)
            .OrderBy(x => x.ArticleId)
            .ThenBy(x => x.ArticleDetailId)
            .ToListAsync(cancellationToken);

        if (order.Status == terminalOrderStatus &&
            reservations.All(x => x.Status == InventoryReservationStatus.Released))
            return ServiceResult.Ok(new { paymentOrderId, reused = true, releasedCount = reservations.Count });

        if (order.SaleId.HasValue || order.PaidAtUtc.HasValue ||
            order.Status == PaymentOrderStatus.Paid ||
            reservations.Any(x => x.Status == InventoryReservationStatus.Consumed))
            return ServiceResult.Conflict("Una reserva consumida o una venta pagada no puede liberarse.");

        if (order.Status is PaymentOrderStatus.Failed or PaymentOrderStatus.Expired or PaymentOrderStatus.Cancelled)
            return ServiceResult.Conflict("La orden ya alcanzó un estado terminal y no puede cambiarse a otro estado.");

        var attempts = await db.PaymentAttempts
            .Where(x => x.PaymentOrderId == paymentOrderId && x.CompanyId == companyId)
            .ToListAsync(cancellationToken);

        var hasUnreconciledAttempt = attempts.Any(attempt =>
            attempt.Status != PaymentAttemptStatus.Created &&
            attempt.Status is not (PaymentAttemptStatus.Rejected or PaymentAttemptStatus.Expired or
                PaymentAttemptStatus.Cancelled));
        if (hasUnreconciledAttempt)
            return ServiceResult.Conflict("No se puede liberar inventario mientras exista un intento enviado, aprobado o de resultado desconocido.");

        // Created garantiza que todavía no se ha enviado una solicitud al proveedor.
        // Solo se transicionará después de validar el cierre y bloquear todos los artículos.
        var createdAttempts = attempts
            .Where(x => x.Status == PaymentAttemptStatus.Created)
            .ToList();

        if (terminalOrderStatus == PaymentOrderStatus.Expired &&
            (!order.ExpiresAtUtc.HasValue || order.ExpiresAtUtc.Value > DateTime.UtcNow))
            return ServiceResult.Conflict("La orden todavía no ha alcanzado su vencimiento.");

        if (order.Status is not (PaymentOrderStatus.Created or PaymentOrderStatus.AwaitingPayment or
            PaymentOrderStatus.Failed or PaymentOrderStatus.Expired or PaymentOrderStatus.Cancelled))
            return ServiceResult.Conflict("La orden no se encuentra en un estado que permita liberar sus reservas.");

        if (reservations.Count == 0)
        {
            var cancellationTime = DateTime.UtcNow;
            foreach (var attempt in createdAttempts)
            {
                attempt.Status = PaymentAttemptStatus.Cancelled;
                attempt.CompletedAtUtc = cancellationTime;
            }

            order.Status = terminalOrderStatus;
            if (terminalOrderStatus == PaymentOrderStatus.Cancelled)
                order.CancelledAtUtc = DateTime.UtcNow;
            order.Version++;
        }
        else
        {
            foreach (var articleId in reservations.Select(x => x.ArticleId).Distinct().OrderBy(x => x))
            {
                if (await locks.LockArticleAsync(articleId, companyId) is null)
                    return ServiceResult.Conflict($"No se pudo bloquear el artículo {articleId} para liberar su reserva.");
            }

            var releasedAt = DateTime.UtcNow;
            foreach (var attempt in createdAttempts)
            {
                attempt.Status = PaymentAttemptStatus.Cancelled;
                attempt.CompletedAtUtc = releasedAt;
            }

            foreach (var reservation in reservations.Where(x => x.Status == InventoryReservationStatus.Active))
            {
                reservation.Status = InventoryReservationStatus.Released;
                reservation.ReleasedAtUtc = releasedAt;
            }

            order.Status = terminalOrderStatus;
            if (terminalOrderStatus == PaymentOrderStatus.Cancelled)
                order.CancelledAtUtc = releasedAt;
            order.Version++;
        }

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        return ServiceResult.Ok(new
        {
            paymentOrderId,
            reused = false,
            releasedCount = reservations.Count(x => x.Status == InventoryReservationStatus.Released)
        });
    }

    public async Task<ServiceResult> ConsumeAsync(
        int paymentOrderId,
        int companyId,
        CancellationToken cancellationToken = default)
    {
        if (paymentOrderId <= 0 || companyId <= 0)
            return ServiceResult.BadRequest("La orden y la empresa son obligatorias.");

        // La venta, el descuento de stock y el consumo de la reserva deben confirmar juntos.
        if (db.Database.IsRelational() && db.Database.CurrentTransaction is null)
            return ServiceResult.Conflict("El consumo de reservas requiere una transacción que incluya la materialización de la venta.");

        var order = await locks.LockPaymentOrderAsync(paymentOrderId, companyId);
        if (order is null)
            return ServiceResult.NotFound("Orden de pago no encontrada.");

        var reservations = await db.InventoryReservations
            .Where(x => x.PaymentOrderId == paymentOrderId && x.CompanyId == companyId)
            .OrderBy(x => x.ArticleId)
            .ThenBy(x => x.ArticleDetailId)
            .ToListAsync(cancellationToken);

        if (reservations.Count == 0)
            return ServiceResult.Conflict("La orden no tiene reservas para consumir.");

        if (order.Status == PaymentOrderStatus.Paid &&
            order.SaleId.HasValue &&
            order.PaidAtUtc.HasValue &&
            reservations.All(x => x.Status == InventoryReservationStatus.Consumed))
            return ServiceResult.Ok(new { paymentOrderId, reused = true, consumedCount = reservations.Count });

        if (order.Status != PaymentOrderStatus.AwaitingPayment)
            return ServiceResult.Conflict("La orden no está esperando un pago y no puede consumir reservas.");

        if (reservations.Any(x => x.Status != InventoryReservationStatus.Active))
            return ServiceResult.Conflict("La orden contiene reservas liberadas o una transición parcial; requiere revisión.");

        var attemptStatuses = await db.PaymentAttempts.AsNoTracking()
            .Where(x => x.PaymentOrderId == paymentOrderId && x.CompanyId == companyId)
            .Select(x => x.Status)
            .ToListAsync(cancellationToken);

        var approvedAttemptCount = attemptStatuses.Count(status =>
            status == PaymentAttemptStatus.Approved);
        if (approvedAttemptCount != 1 ||
            attemptStatuses.Any(status => status is not (PaymentAttemptStatus.Approved or PaymentAttemptStatus.Rejected or
                PaymentAttemptStatus.Expired or PaymentAttemptStatus.Cancelled)))
            return ServiceResult.Conflict("Solo se pueden consumir reservas después de validar un único cobro aprobado y reconciliar los demás intentos.");

        foreach (var articleId in reservations.Select(x => x.ArticleId).Distinct().OrderBy(x => x))
        {
            if (await locks.LockArticleAsync(articleId, companyId) is null)
                return ServiceResult.Conflict($"No se pudo bloquear el artículo {articleId} para consumir su reserva.");
        }

        var consumedAt = DateTime.UtcNow;
        foreach (var reservation in reservations)
        {
            reservation.Status = InventoryReservationStatus.Consumed;
            reservation.ConsumedAtUtc = consumedAt;
        }

        order.Version++;
        await db.SaveChangesAsync(cancellationToken);

        return ServiceResult.Ok(new
        {
            paymentOrderId,
            reused = false,
            consumedCount = reservations.Count
        });
    }

    public async Task<decimal?> GetAvailableQuantityAsync(
        int articleId,
        int companyId,
        CancellationToken cancellationToken = default)
    {
        var article = await db.Articles.AsNoTracking()
            .Where(x => x.Id == articleId && x.CompanyId == companyId)
            .Select(x => new { x.Stock })
            .SingleOrDefaultAsync(cancellationToken);
        if (article is null)
            return null;

        var reserved = await GetReservedQuantityAsync(articleId, companyId, cancellationToken);
        return Math.Max(0m, article.Stock - reserved);
    }

    public async Task<IReadOnlyCollection<int>> GetActiveReservedUnitIdsAsync(
        int articleId,
        int companyId,
        CancellationToken cancellationToken = default)
    {
        return await db.InventoryReservations.AsNoTracking()
            .Where(x => x.CompanyId == companyId &&
                x.ArticleId == articleId &&
                x.ArticleDetailId.HasValue &&
                x.Status == InventoryReservationStatus.Active)
            .Select(x => x.ArticleDetailId!.Value)
            .ToListAsync(cancellationToken);
    }

    private async Task<decimal> GetReservedQuantityAsync(
        int articleId,
        int companyId,
        CancellationToken cancellationToken)
    {
        var reserved = await db.InventoryReservations.AsNoTracking()
            .Where(x => x.CompanyId == companyId &&
                x.ArticleId == articleId &&
                x.Status == InventoryReservationStatus.Active)
            .SumAsync(x => (decimal?)x.Quantity, cancellationToken);
        return reserved ?? 0m;
    }

    private static bool TryBuildPlans(
        IReadOnlyCollection<PaymentOrderItem> items,
        IReadOnlyCollection<SerializedReservationSelection>? serializedUnits,
        out List<ReservationPlan> plans,
        out string? error)
    {
        plans = [];
        error = null;

        var selections = serializedUnits ?? [];
        if (selections.Any(x => x.ArticleId <= 0 || x.ArticleDetailIds is null))
        {
            error = "La selección de unidades serializadas no es válida.";
            return false;
        }

        if (selections.GroupBy(x => x.ArticleId).Any(group => group.Count() > 1))
        {
            error = "No se puede enviar más de una selección de series para el mismo artículo.";
            return false;
        }

        var selectionsByArticle = selections.ToDictionary(x => x.ArticleId, x => x.ArticleDetailIds);
        var articleIds = items.Select(x => x.ArticleId).ToHashSet();
        if (selectionsByArticle.Keys.Any(id => !articleIds.Contains(id)))
        {
            error = "La selección contiene series de un artículo que no pertenece a la orden.";
            return false;
        }

        var allSelectedIds = selections.SelectMany(x => x.ArticleDetailIds).ToList();
        if (allSelectedIds.Any(id => id <= 0) || allSelectedIds.Distinct().Count() != allSelectedIds.Count)
        {
            error = "Las unidades serializadas deben ser válidas y no repetirse.";
            return false;
        }

        foreach (var group in items.GroupBy(x => x.ArticleId).OrderBy(x => x.Key))
        {
            if (group.Any(x => x.Quantity <= 0) ||
                group.Select(x => x.TrackingModeSnapshot).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
            {
                error = $"Las líneas del artículo {group.Key} contienen cantidades o tipos de seguimiento incoherentes.";
                return false;
            }

            var quantity = group.Sum(x => x.Quantity);
            var isSerialized = string.Equals(
                group.First().TrackingModeSnapshot, nameof(TrackingMode.Serialized), StringComparison.OrdinalIgnoreCase);

            if (isSerialized)
            {
                if (quantity != decimal.Truncate(quantity) ||
                    !selectionsByArticle.TryGetValue(group.Key, out var detailIds) ||
                    detailIds.Count != quantity ||
                    detailIds.Distinct().Count() != detailIds.Count)
                {
                    error = $"Selecciona exactamente una serie distinta por cada unidad del artículo {group.Key}.";
                    return false;
                }

                plans.AddRange(detailIds.OrderBy(x => x).Select(id => new ReservationPlan(group.Key, 1m, id)));
            }
            else
            {
                if (selectionsByArticle.ContainsKey(group.Key))
                {
                    error = $"El artículo {group.Key} no admite selección de series.";
                    return false;
                }

                plans.Add(new ReservationPlan(group.Key, quantity, null));
            }
        }

        return true;
    }

    private Task<IDbContextTransaction?> BeginOwnedTransactionAsync(CancellationToken cancellationToken)
    {
        if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
            return Task.FromResult<IDbContextTransaction?>(null);

        return BeginTransactionAsync(cancellationToken);
    }

    private async Task<IDbContextTransaction?> BeginTransactionAsync(CancellationToken cancellationToken) =>
        await db.Database.BeginTransactionAsync(cancellationToken);
}