using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

public sealed class WarehouseTransferService(
    AppDbContext db,
    IPessimisticLockRepository locks,
    IInventoryScopeService inventoryScope,
    IInventoryReservationService reservations) : IWarehouseTransferService
{
    public async Task<ServiceResult> GetAsync(int companyId, int userId, bool isDeveloper, int? inventoryId, CancellationToken ct = default)
    {
        if (companyId <= 0 || userId <= 0) return ServiceResult.BadRequest("El ámbito de empresa y usuario no es válido.");
        var accessible = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, excludeMaster: true);
        var query = db.WarehouseTransfers.AsNoTracking()
            .Where(x => x.CompanyId == companyId && accessible.Contains(x.InventoryId));
        if (inventoryId.HasValue) query = query.Where(x => x.InventoryId == inventoryId.Value);
        var headers = await query.OrderByDescending(x => x.CreatedAtUtc)
            .Select(x => new
            {
                x.Id, x.InventoryId, x.SourceWarehouseId,
                SourceWarehouse = db.Warehouses.Where(w => w.Id == x.SourceWarehouseId).Select(w => w.Name).FirstOrDefault(),
                x.DestinationWarehouseId,
                DestinationWarehouse = db.Warehouses.Where(w => w.Id == x.DestinationWarehouseId).Select(w => w.Name).FirstOrDefault(),
                x.Status, x.Notes, x.CreatedByUserId, x.CreatedAtUtc, x.CompletedAtUtc
            }).ToListAsync(ct);
        var ids = headers.Select(x => x.Id).ToArray();
        var lines = await db.WarehouseTransferLines.AsNoTracking().Where(x => ids.Contains(x.TransferId))
            .Join(db.Articles.AsNoTracking(), line => line.ArticleId, article => article.Id,
                (line, article) => new { line.TransferId, line.Id, line.ArticleId, ArticleName = article.Name, line.Quantity })
            .ToListAsync(ct);
        var rows = headers.Select(header => new
        {
            header.Id, header.InventoryId, header.SourceWarehouseId, header.SourceWarehouse,
            header.DestinationWarehouseId, header.DestinationWarehouse, header.Status, header.Notes,
            header.CreatedByUserId, header.CreatedAtUtc, header.CompletedAtUtc,
            Lines = lines.Where(line => line.TransferId == header.Id).ToArray()
        }).ToArray();
        return ServiceResult.Ok(rows);
    }

    public async Task<ServiceResult> CreateAsync(WarehouseTransferCreateRequest request, int companyId, int userId, bool isDeveloper, CancellationToken ct = default)
    {
        if (request.InventoryId <= 0 || request.SourceWarehouseId <= 0 || request.DestinationWarehouseId <= 0 ||
            request.SourceWarehouseId == request.DestinationWarehouseId || request.IdempotencyKey == Guid.Empty)
            return ServiceResult.BadRequest("Inventario, almacenes distintos y clave de idempotencia son obligatorios.");
        if (request.Lines is null || request.Lines.Count == 0 || request.Lines.Count > 200)
            return ServiceResult.BadRequest("La transferencia debe incluir entre 1 y 200 líneas.");
        if (request.Notes?.Length > 1000) return ServiceResult.BadRequest("Las notas admiten hasta 1000 caracteres.");
        if (request.Lines.Any(x => x.ArticleId <= 0 || x.Quantity <= 0 || decimal.Round(x.Quantity, 2) != x.Quantity || x.InventoryLotId.HasValue))
            return ServiceResult.BadRequest("Cada línea requiere artículo y cantidad positiva de hasta dos decimales. La transferencia por lote se habilitará en la siguiente etapa.");
        if (request.Lines.GroupBy(x => x.ArticleId).Any(g => g.Count() > 1))
            return ServiceResult.BadRequest("No repitas un artículo; consolida su cantidad en una sola línea.");

        var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true, excludeMaster: true);
        if (!await writable.AnyAsync(x => x == request.InventoryId, ct)) return ServiceResult.Forbid();

        var existing = await db.WarehouseTransfers.AsNoTracking()
            .Where(x => x.CompanyId == companyId && x.IdempotencyKey == request.IdempotencyKey)
            .Select(x => new { x.Id, x.InventoryId, x.Status }).FirstOrDefaultAsync(ct);
        if (existing is not null)
        {
            if (existing.InventoryId != request.InventoryId) return ServiceResult.Conflict("La clave de idempotencia ya fue utilizada para otra operación.");
            return ServiceResult.Ok(new { existing.Id, existing.Status, reused = true });
        }

        var warehouses = await db.Warehouses.Where(x => x.CompanyId == companyId && x.InventoryId == request.InventoryId &&
                x.IsActive && (x.Id == request.SourceWarehouseId || x.Id == request.DestinationWarehouseId))
            .Select(x => x.Id).ToListAsync(ct);
        if (warehouses.Count != 2) return ServiceResult.BadRequest("Los dos almacenes deben estar activos y pertenecer al inventario seleccionado.");

        var articleIds = request.Lines.Select(x => x.ArticleId).ToArray();
        var articles = await db.Articles.AsNoTracking()
            .Where(x => articleIds.Contains(x.Id) && x.CompanyId == companyId &&
                x.InventoryId == request.InventoryId && x.IsActive)
            .Select(x => new { x.Id, x.Tracking })
            .ToListAsync(ct);
        if (articles.Count != articleIds.Length)
            return ServiceResult.BadRequest("Uno o más artículos no pertenecen al inventario o están inactivos.");

        var serializedArticleIds = articles
            .Where(x => string.Equals(x.Tracking.ToString(), "Serialized", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Id)
            .ToHashSet();
        if (request.Lines.Any(line => serializedArticleIds.Contains(line.ArticleId) &&
            (line.Quantity != decimal.Truncate(line.Quantity) || line.Quantity > int.MaxValue)))
            return ServiceResult.BadRequest("La transferencia de artículos serializados requiere una cantidad entera de unidades.");

        await using var createTx = await db.Database.BeginTransactionAsync(ct);
        var transfer = new WarehouseTransfer
        {
            CompanyId = companyId, InventoryId = request.InventoryId,
            SourceWarehouseId = request.SourceWarehouseId, DestinationWarehouseId = request.DestinationWarehouseId,
            CreatedByUserId = userId, IdempotencyKey = request.IdempotencyKey,
            Status = "Draft", Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            CreatedAtUtc = DateTime.UtcNow
        };
        db.WarehouseTransfers.Add(transfer);
        try
        {
            await db.SaveChangesAsync(ct);
            foreach (var line in request.Lines)
                db.WarehouseTransferLines.Add(new WarehouseTransferLine { TransferId = transfer.Id, ArticleId = line.ArticleId, Quantity = line.Quantity });
            await db.SaveChangesAsync(ct);
            await createTx.CommitAsync(ct);
            return ServiceResult.Created(new { transfer.Id, transfer.Status, transfer.CreatedAtUtc });
        }
        catch (DbUpdateException)
        {
            await createTx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            var duplicate = await db.WarehouseTransfers.AsNoTracking()
                .Where(x => x.CompanyId == companyId && x.IdempotencyKey == request.IdempotencyKey)
                .Select(x => new { x.Id, x.InventoryId, x.Status }).FirstOrDefaultAsync(ct);
            if (duplicate is not null && duplicate.InventoryId == request.InventoryId)
                return ServiceResult.Ok(new { duplicate.Id, duplicate.Status, reused = true });
            return ServiceResult.Conflict("No se pudo registrar la transferencia; verifica la clave de idempotencia.");
        }
    }

    public async Task<ServiceResult> CompleteAsync(int transferId, int companyId, int userId, bool isDeveloper, CancellationToken ct = default)
    {
        var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true, excludeMaster: true);
        if (!await db.WarehouseTransfers.AnyAsync(x => x.Id == transferId && x.CompanyId == companyId && writable.Contains(x.InventoryId), ct))
            return ServiceResult.Forbid();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var transfer = await db.WarehouseTransfers
            .FromSqlInterpolated($"SELECT * FROM \"WarehouseTransfers\" WHERE \"Id\" = {transferId} AND \"CompanyId\" = {companyId} FOR UPDATE")
            .FirstOrDefaultAsync(ct);
        if (transfer is null) return ServiceResult.NotFound("Transferencia no encontrada.");
        if (transfer.Status == "Completed") return ServiceResult.Ok(new { transfer.Id, transfer.Status, alreadyCompleted = true });
        if (transfer.Status != "Draft") return ServiceResult.Conflict("Solo se pueden completar transferencias en borrador.");
        var lines = await db.WarehouseTransferLines.Where(x => x.TransferId == transfer.Id)
            .OrderBy(x => x.ArticleId).ToListAsync(ct);
        if (lines.Count == 0) return ServiceResult.Conflict("La transferencia no contiene líneas.");

        var activeWarehouses = await db.Warehouses.CountAsync(x =>
            x.CompanyId == companyId && x.InventoryId == transfer.InventoryId && x.IsActive &&
            (x.Id == transfer.SourceWarehouseId || x.Id == transfer.DestinationWarehouseId), ct);
        if (activeWarehouses != 2)
            return ServiceResult.Conflict("Los almacenes de origen y destino deben seguir activos y pertenecer al inventario.");

        foreach (var line in lines)
        {
            var article = await locks.LockArticleAsync(line.ArticleId, companyId);
            if (article is null || !article.IsActive || article.InventoryId != transfer.InventoryId)
                return ServiceResult.Conflict($"El artículo {line.ArticleId} ya no pertenece al inventario o está inactivo.");

            var isSerialized = string.Equals(article.Tracking.ToString(), "Serialized", StringComparison.OrdinalIgnoreCase);
            if (isSerialized)
            {
                if (line.Quantity != decimal.Truncate(line.Quantity) || line.Quantity > int.MaxValue)
                    return ServiceResult.Conflict($"La cantidad del artículo serializado {line.ArticleId} debe ser un número entero.");

                var requiredUnits = (int)line.Quantity;
                var units = await db.Set<ArticleDetails>().FromSqlInterpolated($"""
                    SELECT detail.*
                    FROM "ArticleDetails" AS detail
                    WHERE detail."ArticleId" = {line.ArticleId}
                      AND detail."IsActive" = TRUE
                      AND detail."WarehouseId" = {transfer.SourceWarehouseId}
                      AND NOT EXISTS (
                          SELECT 1
                          FROM "InventoryReservations" AS reservation
                          WHERE reservation."ArticleDetailId" = detail."Id"
                            AND reservation."CompanyId" = {companyId}
                            AND reservation."Status" = 'Active'
                      )
                      AND NOT EXISTS (
                          SELECT 1
                          FROM "ArticleUnitOperations" AS operation
                          WHERE operation."ArticleDetailId" = detail."Id"
                            AND operation."CompanyId" = {companyId}
                            AND operation."IsReversed" = FALSE
                      )
                    ORDER BY detail."Id"
                    LIMIT {requiredUnits}
                    FOR UPDATE
                    """).ToListAsync(ct);

                if (units.Count != requiredUnits)
                    return ServiceResult.Conflict($"No hay suficientes unidades serializadas disponibles en el almacén de origen para el artículo {line.ArticleId}. Verifica series, reservas y asignaciones vigentes.");

                foreach (var unit in units)
                    unit.WarehouseId = transfer.DestinationWarehouseId;
            }
            else
            {
                // Una transferencia consume existencias del almacén de origen, no el saldo agregado
                // ni el saldo del almacén predeterminado. Las reservas también deben pertenecer
                // al almacén del que se está retirando stock.
                var sourceStock = await db.WarehouseStocks.AsNoTracking()
                    .Where(x => x.CompanyId == companyId &&
                        x.WarehouseId == transfer.SourceWarehouseId &&
                        x.ArticleId == line.ArticleId)
                    .Select(x => (decimal?)x.Quantity)
                    .SingleOrDefaultAsync(ct) ?? 0m;
                var reservedInSource = await db.InventoryReservations.AsNoTracking()
                    .Where(x => x.CompanyId == companyId &&
                        x.ArticleId == line.ArticleId &&
                        x.WarehouseId == transfer.SourceWarehouseId &&
                        x.Status == InventoryAPI.Models.Payments.InventoryReservationStatus.Active)
                    .SumAsync(x => (decimal?)x.Quantity, ct) ?? 0m;
                var availableInSource = Math.Max(0m, sourceStock - reservedInSource);

                if (line.Quantity > availableInSource)
                    return ServiceResult.Conflict($"Stock reservado o insuficiente en el almacén de origen para el artículo {line.ArticleId}.");
            }

            var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "WarehouseStocks"
                SET "Quantity" = "Quantity" - {line.Quantity}, "UpdatedAtUtc" = NOW()
                WHERE "CompanyId" = {companyId} AND "WarehouseId" = {transfer.SourceWarehouseId}
                  AND "ArticleId" = {line.ArticleId} AND "Quantity" >= {line.Quantity};
                """, ct);
            if (affected != 1) return ServiceResult.Conflict($"Stock insuficiente en el almacén de origen para el artículo {line.ArticleId}.");

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "WarehouseStocks" ("CompanyId", "WarehouseId", "ArticleId", "Quantity", "UpdatedAtUtc")
                VALUES ({companyId}, {transfer.DestinationWarehouseId}, {line.ArticleId}, {line.Quantity}, NOW())
                ON CONFLICT ("WarehouseId", "ArticleId")
                DO UPDATE SET "Quantity" = "WarehouseStocks"."Quantity" + EXCLUDED."Quantity",
                              "UpdatedAtUtc" = NOW();
                """, ct);
        }

        transfer.Status = "Completed";
        transfer.CompletedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ServiceResult.Ok(new { transfer.Id, transfer.Status, transfer.CompletedAtUtc });
    }

    public async Task<ServiceResult> CancelAsync(int transferId, int companyId, int userId, bool isDeveloper, CancellationToken ct = default)
    {
        var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true, excludeMaster: true);
        if (!await db.WarehouseTransfers.AnyAsync(x => x.Id == transferId &&
            x.CompanyId == companyId && writable.Contains(x.InventoryId), ct))
            return ServiceResult.NotFound("Transferencia no encontrada.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var transfer = await db.WarehouseTransfers
            .FromSqlInterpolated($"SELECT * FROM \"WarehouseTransfers\" WHERE \"Id\" = {transferId} AND \"CompanyId\" = {companyId} FOR UPDATE")
            .FirstOrDefaultAsync(ct);
        if (transfer is null) return ServiceResult.NotFound("Transferencia no encontrada.");
        if (transfer.Status == "Cancelled") return ServiceResult.Ok(new { transfer.Id, transfer.Status, alreadyCancelled = true });
        if (transfer.Status != "Draft") return ServiceResult.Conflict("Una transferencia completada no se puede cancelar; requiere un movimiento compensatorio.");
        transfer.Status = "Cancelled";
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ServiceResult.Ok(new { transfer.Id, transfer.Status });
    }
}
