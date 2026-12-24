using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Repositories;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

public class MovementService(
    IWorkFlow workFlow,
    AppDbContext db,
    IPessimisticLockRepository locks,
    IInventoryScopeService inventoryScope,
    IInventoryReservationService inventoryReservations) : WorkContainer<Movement>(workFlow), IMovementService
{
    public async Task<ServiceResult> GetMasterHistoryAsync(
        int companyId,
        int? inventoryId,
        int? userId,
        int? actorUserId,
        int? actionId,
        DateTimeOffset? fromDate,
        DateTimeOffset? toDate,
        int page,
        int pageSize)
    {
        if (actionId.HasValue && actionId.Value is not (1 or 2 or 3))
            return ServiceResult.BadRequest("Tipo válido: 1 entrada, 2 salida, 3 custodia.");
        if (fromDate.HasValue && toDate.HasValue && fromDate > toDate)
            return ServiceResult.BadRequest("El rango de fechas no es válido.");

        page = Math.Clamp(page, 1, 1000000);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var rows =
            from movement in db.Movements.AsNoTracking()
            join article in db.Articles.AsNoTracking() on movement.ArticleId equals article.Id
            join inventory in db.Inventories.AsNoTracking() on article.InventoryId equals inventory.Id
            where movement.CompanyId == companyId && article.CompanyId == companyId &&
                inventory.CompanyId == companyId && !inventory.IsMaster &&
                (movement.ActionId == 1 || movement.ActionId == 2 || movement.ActionId == 3)
            select new
            {
                movement.Id,
                movement.MovementDate,
                movement.ActionId,
                movement.Amount,
                movement.EmployeeId,
                movement.Observation,
                InventoryId = inventory.Id,
                InventoryName = inventory.Alias ?? inventory.InventoryName,
                UserId = inventory.UserId,
                Username = inventory.Username,
                ActorUserId = db.Employees.Where(e => e.Id == movement.EmployeeId &&
                    e.CompanyId == companyId).Select(e => e.UserId).FirstOrDefault(),
                ArticleId = article.Id,
                ArticleName = article.Name,
                ArticleCode = article.Code
            };

        if (inventoryId.HasValue) rows = rows.Where(x => x.InventoryId == inventoryId.Value);
        if (userId.HasValue) rows = rows.Where(x => x.UserId == userId.Value);
        if (actorUserId.HasValue) rows = rows.Where(x => x.ActorUserId == actorUserId.Value);
        if (actionId.HasValue) rows = rows.Where(x => x.ActionId == actionId.Value);
        if (fromDate.HasValue) rows = rows.Where(x => x.MovementDate >= fromDate.Value.UtcDateTime);
        if (toDate.HasValue) rows = rows.Where(x => x.MovementDate <= toDate.Value.UtcDateTime);

        var total = await rows.CountAsync();
        var items = await rows.OrderByDescending(x => x.MovementDate)
            .ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return ServiceResult.Ok(new { items, total, page, pageSize });
    }

    public async Task<List<Movement>> GetVisibleMovementsAsync(int companyId, int userId, bool isDeveloper)
    {
        var accessible = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: false, excludeMaster: false);
        return await db.Movements.AsNoTracking()
            .Where(m => m.CompanyId == companyId &&
                db.Articles.Any(a => a.Id == m.ArticleId && accessible.Contains(a.InventoryId)))
            .ToListAsync();
    }

    public async Task<Movement?> GetVisibleMovementByIdAsync(int id, int companyId, int userId, bool isDeveloper)
    {
        var movement = await GetByIdAsync(id);
        if (movement is null || movement.CompanyId != companyId) return null;

        var accessible = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: false, excludeMaster: false);
        var hasAccess = await db.Articles.AnyAsync(a => a.Id == movement.ArticleId && accessible.Contains(a.InventoryId));
        return hasAccess ? movement : null;
    }

    public async Task<ServiceResult> CreateAuthorizedMovementAsync(Movement movement, int companyId, int userId, bool isDeveloper)
    {
        movement.CompanyId = companyId;
        var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true, excludeMaster: false);
        if (!await db.Articles.AnyAsync(a => a.Id == movement.ArticleId && writable.Contains(a.InventoryId)))
            return ServiceResult.Forbid();

        if (movement.ActionId == 3)
            return ServiceResult.BadRequest("Las entregas se crean mediante /api/Assignments.");

        try
        {
            movement.EmployeeId = await db.Employees
                .Where(e => e.CompanyId == companyId && e.UserId == userId)
                .Select(e => (int?)e.Id)
                .FirstOrDefaultAsync();

            var success = await CreateAsync(movement);
            return success
                ? ServiceResult.Created(movement)
                : ServiceResult.BadRequest("No se pudo registrar el movimiento.");
        }
        catch (ArgumentException e)
        {
            return ServiceResult.BadRequest(e.Message);
        }
        catch (InvalidOperationException e)
        {
            return ServiceResult.Conflict(e.Message);
        }
    }

    public async Task<object> GetVisibleCancellationsAsync(int companyId, int userId, bool isDeveloper)
    {
        var accessible = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: false, excludeMaster: false);
        return await db.MovementCancellations.AsNoTracking()
            .Where(c => c.CompanyId == companyId &&
                db.Movements.Any(m => m.Id == c.OriginalMovementId &&
                    db.Articles.Any(a => a.Id == m.ArticleId && accessible.Contains(a.InventoryId))))
            .Select(c => new { c.OriginalMovementId, c.ReversalMovementId, c.CancelledAt, c.Reason })
            .ToListAsync();
    }

    public async Task<ServiceResult> CancelAuthorizedMovementAsync(int id, int companyId, int userId, bool isDeveloper, string reason)
    {
        var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true, excludeMaster: false);
        var permitted = await db.Movements.AnyAsync(m => m.Id == id && m.CompanyId == companyId &&
            db.Articles.Any(a => a.Id == m.ArticleId && writable.Contains(a.InventoryId)));
        if (!permitted) return ServiceResult.Forbid();

        var (success, error) = await CancelStockMovementAsync(id, companyId, userId, reason);
        return success
            ? ServiceResult.Ok(new { message = "Movimiento revertido y stock actualizado." })
            : ServiceResult.Conflict(error);
    }

    public override async Task<bool> CreateAsync(Movement movement)
    {
        if (movement.CompanyId <= 0 || movement.ArticleId <= 0 || movement.Amount is null or <= 0)
            throw new ArgumentException("Artículo, empresa y cantidad positiva son obligatorios.");
        if (movement.ActionId is not (1 or 2))
            throw new ArgumentException("Para asignaciones usa /api/Assignments; solo entradas (1) y salidas (2) son admitidas aquí.");
        if (movement.LotCode?.Length > 80)
            throw new ArgumentException("El código de lote admite hasta 80 caracteres.");
        if (movement.ManufacturedOn.HasValue && movement.ExpiresOn.HasValue &&
            movement.ExpiresOn.Value < movement.ManufacturedOn.Value)
            throw new ArgumentException("El vencimiento del lote no puede ser anterior a su fecha de fabricación.");

        await using var transaction = await db.Database.BeginTransactionAsync();
        var article = await locks.LockArticleAsync(movement.ArticleId, movement.CompanyId);
        if (article is null || !article.IsActive)
            throw new InvalidOperationException("Artículo inexistente o inactivo.");
        if (article.Tracking.ToString() == "Serialized" && movement.Amount != decimal.Truncate(movement.Amount.Value))
            throw new ArgumentException("Un artículo serializado requiere cantidades enteras.");
        if (article.Tracking.ToString() == "Serialized")
            throw new InvalidOperationException("Para serializados, registra primero cada unidad y usa venta/asignación con su ID; no se permite ajuste por cantidad.");

        var delta = movement.ActionId == 1 ? movement.Amount.Value : -movement.Amount.Value;
        var isMasterInventory = await IsMasterInventoryAsync(article);
        var warehouseId = isMasterInventory
            ? null
            : await ResolveWarehouseIdAsync(article, movement.WarehouseId);
        if (!isMasterInventory && !warehouseId.HasValue)
            throw new InvalidOperationException("No existe un almacén activo válido para este artículo.");

        InventoryLotSaleAllocator.AllocationResult? lotAllocation = null;
        if (delta < 0)
        {
            var availableQuantity = await GetAvailableQuantityInWarehouseAsync(article, warehouseId);
            if (!availableQuantity.HasValue || -delta > availableQuantity.Value)
                throw new InvalidOperationException("Stock disponible insuficiente en el almacén seleccionado; parte del inventario está reservado para un cobro pendiente.");

            if (!isMasterInventory)
            {
                lotAllocation = await InventoryLotSaleAllocator.AllocateAsync(db, article, warehouseId, -delta);
                if (!lotAllocation.Success)
                    throw new InvalidOperationException(lotAllocation.Error ?? "No se pudo asignar stock por lote.");
            }
        }

        if (article.Stock + delta < 0)
            throw new InvalidOperationException("Stock insuficiente para completar la operación.");

        if (delta > 0 && !isMasterInventory && warehouseId.HasValue)
        {
            // If this is the first lot-tracked receipt, preserve any pre-existing
            // warehouse balance as an explicit opening lot before adding the receipt.
            await InventoryLotOpeningBalance.EnsureAsync(
                db, movement.CompanyId, warehouseId.Value, article.Id, DateTime.UtcNow);
        }

        await ApplyWarehouseDeltaAsync(article, warehouseId, delta);
        movement.WarehouseId = warehouseId;
        article.Stock += delta;
        article.ModificationDate = DateTime.UtcNow;
        movement.Id = 0;
        movement.MovementDate = DateTime.UtcNow;
        db.Movements.Add(movement);
        await db.SaveChangesAsync();

        if (!isMasterInventory && warehouseId.HasValue)
        {
            if (delta > 0)
            {
                var lotCode = string.IsNullOrWhiteSpace(movement.LotCode)
                    ? $"MOV-{movement.Id}"
                    : movement.LotCode.Trim();
                var lot = await db.InventoryLots.SingleOrDefaultAsync(x =>
                    x.CompanyId == movement.CompanyId && x.WarehouseId == warehouseId.Value &&
                    x.ArticleId == article.Id && x.LotCode == lotCode);
                if (lot is null)
                {
                    lot = new InventoryLot
                    {
                        CompanyId = movement.CompanyId,
                        WarehouseId = warehouseId.Value,
                        ArticleId = article.Id,
                        LotCode = lotCode,
                        ManufacturedOn = movement.ManufacturedOn,
                        ExpiresOn = movement.ExpiresOn,
                        ReceivedQuantity = movement.Amount.Value,
                        AvailableQuantity = movement.Amount.Value,
                        CreatedAtUtc = movement.MovementDate
                    };
                    db.InventoryLots.Add(lot);
                    await db.SaveChangesAsync();
                }
                else
                {
                    if (lot.ManufacturedOn != movement.ManufacturedOn || lot.ExpiresOn != movement.ExpiresOn)
                        throw new InvalidOperationException("El código de lote ya existe con fechas de fabricación o vencimiento diferentes.");
                    lot.ReceivedQuantity += movement.Amount.Value;
                    lot.AvailableQuantity += movement.Amount.Value;
                }

                db.MovementLotAllocations.Add(new MovementLotAllocation
                {
                    CompanyId = movement.CompanyId,
                    MovementId = movement.Id,
                    WarehouseId = warehouseId.Value,
                    InventoryLotId = lot.Id,
                    LotCodeSnapshot = lotCode,
                    ManufacturedOnSnapshot = movement.ManufacturedOn,
                    ExpiresOnSnapshot = movement.ExpiresOn,
                    Quantity = movement.Amount.Value,
                    Effect = "Receipt"
                });
            }
            else if (lotAllocation?.IsLotTracked == true)
            {
                foreach (var slice in lotAllocation.Slices)
                {
                    db.MovementLotAllocations.Add(new MovementLotAllocation
                    {
                        CompanyId = movement.CompanyId,
                        MovementId = movement.Id,
                        WarehouseId = warehouseId.Value,
                        InventoryLotId = slice.Lot.Id,
                        LotCodeSnapshot = slice.Lot.LotCode,
                        ManufacturedOnSnapshot = slice.Lot.ManufacturedOn,
                        ExpiresOnSnapshot = slice.Lot.ExpiresOn,
                        Quantity = slice.Quantity,
                        Effect = "Issue"
                    });
                }
            }
        }

        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return true;
    }

    public async Task<(bool Success, string Error)> CancelStockMovementAsync(
        int originalId, int companyId, int userId, string reason)
    {
        if (userId <= 0 || companyId <= 0 || string.IsNullOrWhiteSpace(reason))
            return (false, "Indica el motivo de anulación.");

        await using var transaction = await db.Database.BeginTransactionAsync();
        var movement = await locks.LockMovementAsync(originalId, companyId);
        if (movement == null) return (false, "Movimiento inexistente.");
        if (movement.ActionId is not (1 or 2))
            return (false, "Las asignaciones se revierten mediante devolución, no anulación.");
        if (!string.IsNullOrWhiteSpace(movement.PaymentMethod) && movement.PaymentMethod != "N/A")
            return (false, "Las ventas se anulan desde el módulo de ventas, no como movimientos aislados.");
        if (movement.Observation?.Contains("Registro inicial del producto", StringComparison.OrdinalIgnoreCase) == true)
            return (false, "El alta inicial no se cancela con este mecanismo.");
        if (await db.MovementCancellations.AnyAsync(c => c.OriginalMovementId == originalId))
            return (false, "Este movimiento ya fue anulado.");

        var article = await locks.LockArticleAsync(movement.ArticleId, companyId);
        if (article == null) return (false, "Artículo original inexistente.");

        var delta = movement.ActionId == 1 ? -(movement.Amount ?? 0m) : (movement.Amount ?? 0m);
        var isMasterInventory = await IsMasterInventoryAsync(article);
        var warehouseId = isMasterInventory
            ? null
            : await ResolveWarehouseIdAsync(article, movement.WarehouseId);
        if (!isMasterInventory && !warehouseId.HasValue)
            return (false, "No existe un almacén activo válido para revertir este movimiento.");

        var lotAllocations = await db.MovementLotAllocations
            .Where(x => x.CompanyId == companyId && x.MovementId == originalId)
            .OrderBy(x => x.InventoryLotId)
            .ToListAsync();
        if (!isMasterInventory && warehouseId.HasValue && lotAllocations.Count == 0 &&
            await db.InventoryLots.AnyAsync(x => x.CompanyId == companyId &&
                x.WarehouseId == warehouseId.Value && x.ArticleId == article.Id))
            return (false, "Este movimiento es anterior al seguimiento por lotes. No se puede anular automáticamente porque no existe trazabilidad del lote original.");

        var reversedAllocations = new List<MovementLotAllocation>();
        foreach (var allocation in lotAllocations)
        {
            InventoryLot? lot;
            if (string.Equals(db.Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal))
            {
                lot = await db.InventoryLots.FromSqlInterpolated($"""
                    SELECT * FROM "InventoryLots" WHERE "Id" = {allocation.InventoryLotId} FOR UPDATE
                    """).SingleOrDefaultAsync();
            }
            else
            {
                lot = await db.InventoryLots.SingleOrDefaultAsync(x => x.Id == allocation.InventoryLotId);
            }

            if (lot is null || lot.CompanyId != companyId ||
                lot.WarehouseId != allocation.WarehouseId || lot.ArticleId != article.Id)
                return (false, "No se puede revertir: el lote original no existe o ya no pertenece al almacén y artículo de la operación.");

            var inverseEffect = allocation.Effect switch
            {
                "Receipt" => "ReceiptReversal",
                "Issue" => "Restore",
                "Restore" => "Issue",
                "ReceiptReversal" => "Receipt",
                _ => null
            };
            if (inverseEffect is null)
                return (false, "La trazabilidad del movimiento contiene un efecto de lote desconocido.");

            var quantity = allocation.Quantity;
            switch (allocation.Effect)
            {
                case "Receipt":
                case "Restore":
                {
                    var reserved = await db.InventoryReservations.AsNoTracking()
                        .Where(x => x.CompanyId == companyId && x.ArticleId == article.Id &&
                            x.WarehouseId == allocation.WarehouseId &&
                            x.Status == InventoryAPI.Models.Payments.InventoryReservationStatus.Active)
                        .SumAsync(x => (decimal?)x.Quantity) ?? 0m;
                    if (lot.AvailableQuantity - reserved < quantity)
                        return (false, "No se puede anular: parte del lote ya fue utilizada o está reservada.");
                    if (allocation.Effect == "Receipt" && lot.ReceivedQuantity < quantity)
                        return (false, "La cantidad recibida del lote ya no permite revertir esta entrada.");
                    lot.AvailableQuantity -= quantity;
                    if (allocation.Effect == "Receipt")
                        lot.ReceivedQuantity -= quantity;
                    break;
                }
                case "Issue":
                    if (lot.AvailableQuantity + quantity > lot.ReceivedQuantity)
                        return (false, "No se puede reponer el lote original: su saldo cambió.");
                    lot.AvailableQuantity += quantity;
                    break;
                case "ReceiptReversal":
                    lot.ReceivedQuantity += quantity;
                    lot.AvailableQuantity += quantity;
                    break;
            }

            reversedAllocations.Add(new MovementLotAllocation
            {
                CompanyId = companyId,
                WarehouseId = allocation.WarehouseId,
                InventoryLotId = allocation.InventoryLotId,
                LotCodeSnapshot = allocation.LotCodeSnapshot,
                ManufacturedOnSnapshot = allocation.ManufacturedOnSnapshot,
                ExpiresOnSnapshot = allocation.ExpiresOnSnapshot,
                Quantity = quantity,
                Effect = inverseEffect
            });
        }

        if (delta < 0)
        {
            var availableQuantity = await GetAvailableQuantityInWarehouseAsync(article, warehouseId);
            if (!availableQuantity.HasValue || -delta > availableQuantity.Value)
                return (false, "No se puede anular: la reducción de stock afectaría existencias o unidades reservadas para pagos pendientes en el almacén original.");
        }
        if (article.Stock + delta < 0)
            return (false, "No se puede anular porque consumiría stock ya utilizado.");

        await ApplyWarehouseDeltaAsync(article, warehouseId, delta);
        article.Stock += delta;
        article.ModificationDate = DateTime.UtcNow;
        var reversed = new Movement
        {
            ArticleId = movement.ArticleId,
            CompanyId = companyId,
            WarehouseId = warehouseId,
            ActionId = movement.ActionId == 1 ? 2 : 1,
            Amount = Math.Abs(delta),
            MovementDate = DateTime.UtcNow,
            Recipient = movement.Recipient,
            Observation = $"REVERSIÓN MOVIMIENTO #{originalId}: {reason.Trim()}"
        };
        db.Movements.Add(reversed);
        await db.SaveChangesAsync();

        foreach (var allocation in reversedAllocations)
        {
            allocation.MovementId = reversed.Id;
            db.MovementLotAllocations.Add(allocation);
        }

        db.MovementCancellations.Add(new MovementCancellation
        {
            OriginalMovementId = originalId,
            ReversalMovementId = reversed.Id,
            CompanyId = companyId,
            CancelledByUserId = userId,
            CancelledAt = DateTime.UtcNow,
            Reason = reason.Trim()
        });
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return (true, string.Empty);
    }
    private async Task<bool> IsMasterInventoryAsync(Article article)
    {
        var isMaster = await db.Inventories.AsNoTracking()
            .Where(x => x.Id == article.InventoryId && x.CompanyId == article.CompanyId)
            .Select(x => (bool?)x.IsMaster)
            .SingleOrDefaultAsync();
        if (!isMaster.HasValue)
            throw new InvalidOperationException("No se pudo validar el inventario del artículo.");
        return isMaster.Value;
    }

    private async Task<decimal?> GetAvailableQuantityInWarehouseAsync(Article article, int? warehouseId)
    {
        var isMaster = await IsMasterInventoryAsync(article);
        if (isMaster)
            return await inventoryReservations.GetAvailableQuantityAsync(article.Id, article.CompanyId);
        if (!warehouseId.HasValue)
            return null;

        var stock = await db.WarehouseStocks.AsNoTracking()
            .Where(x => x.CompanyId == article.CompanyId && x.WarehouseId == warehouseId.Value && x.ArticleId == article.Id)
            .Select(x => (decimal?)x.Quantity)
            .SingleOrDefaultAsync() ?? 0m;
        var reserved = await db.InventoryReservations.AsNoTracking()
            .Where(x => x.CompanyId == article.CompanyId && x.ArticleId == article.Id &&
                x.WarehouseId == warehouseId.Value &&
                x.Status == InventoryAPI.Models.Payments.InventoryReservationStatus.Active)
            .SumAsync(x => (decimal?)x.Quantity) ?? 0m;

        return Math.Max(0m, stock - reserved);
    }

    private async Task<int?> ResolveWarehouseIdAsync(Article article, int? requestedWarehouseId)
    {
        if (await IsMasterInventoryAsync(article))
            return null;
        var query = db.Warehouses.Where(w => w.CompanyId == article.CompanyId && w.InventoryId == article.InventoryId && w.IsActive);
        query = requestedWarehouseId.HasValue ? query.Where(w => w.Id == requestedWarehouseId.Value) : query.Where(w => w.IsDefault);
        return await query.Select(w => (int?)w.Id).FirstOrDefaultAsync();
    }

    private async Task ApplyWarehouseDeltaAsync(Article article, int? warehouseId, decimal delta)
    {
        if (await IsMasterInventoryAsync(article))
            return;
        if (!warehouseId.HasValue)
            throw new InvalidOperationException("No existe un almacén válido para aplicar el movimiento.");
        await db.Database.ExecuteSqlRawAsync("SELECT set_config('omnistock.warehouse_stock_managed', 'on', TRUE);");
        if (delta < 0)
        {
            var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "WarehouseStocks" SET "Quantity" = "Quantity" + {delta}, "UpdatedAtUtc" = NOW()
                WHERE "CompanyId" = {article.CompanyId} AND "WarehouseId" = {warehouseId.Value}
                  AND "ArticleId" = {article.Id} AND "Quantity" >= {-delta};
                """);
            if (affected != 1) throw new InvalidOperationException("Stock insuficiente en el almacén seleccionado.");
            return;
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "WarehouseStocks" ("CompanyId", "WarehouseId", "ArticleId", "Quantity", "UpdatedAtUtc")
            VALUES ({article.CompanyId}, {warehouseId.Value}, {article.Id}, {delta}, NOW())
            ON CONFLICT ("WarehouseId", "ArticleId")
            DO UPDATE SET "Quantity" = "WarehouseStocks"."Quantity" + EXCLUDED."Quantity", "UpdatedAtUtc" = NOW();
            """);
    }

}
