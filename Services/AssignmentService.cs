using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

public sealed class AssignmentService(
    AppDbContext db,
    IWebHostEnvironment environment,
    IPrivateMediaStorage storage,
    IPessimisticLockRepository locks,
    ILogger<AssignmentService> logger,
    IInventoryReservationService inventoryReservations) : IAssignmentService
{
    private IQueryable<ArticleAssignment> Visible(int companyId, int userId, bool isDeveloper) =>
        db.ArticleAssignments.AsNoTracking().Where(a => a.CompanyId == companyId &&
            (isDeveloper || a.AssignedByUserId == userId || a.RecipientUserId == userId ||
             db.Inventories.Any(i => i.Id == a.InventoryId && i.UserId == userId)));

    private IQueryable<AssignmentSummary> Display(IQueryable<ArticleAssignment> query) =>
        query.Select(a => new AssignmentSummary(
            a.Id, a.ArticleId, a.InventoryId, a.RecipientName, a.RecipientUserId,
            a.AssignedByUserId, a.AssignedAt, a.Quantity, a.ReturnedQuantity,
            a.Quantity - a.ReturnedQuantity,
            a.Quantity <= a.ReturnedQuantity ? "Devuelto" : "Asignado",
            a.Observation, a.EvidencePath != null,
            db.Articles.Where(t => t.Id == a.ArticleId).Select(t => t.Name).FirstOrDefault(),
            db.Articles.Where(t => t.Id == a.ArticleId).Select(t => t.Code).FirstOrDefault(),
            db.Articles.Where(t => t.Id == a.ArticleId).Select(t => t.MeasurementUnit).FirstOrDefault()));

    public async Task<List<AssignmentSummary>> GetOutgoingAsync(int companyId, int userId, bool isDeveloper)
    {
        var query = Visible(companyId, userId, isDeveloper).Where(a => isDeveloper || a.AssignedByUserId == userId ||
            db.Inventories.Any(i => i.Id == a.InventoryId && i.UserId == userId));
        return await Display(query.OrderByDescending(a => a.AssignedAt)).ToListAsync();
    }

    public async Task<List<AssignmentSummary>> GetReceivedAsync(int companyId, int userId)
    {
        return await Display(db.ArticleAssignments.AsNoTracking()
            .Where(a => a.CompanyId == companyId && a.RecipientUserId == userId)
            .OrderByDescending(a => a.AssignedAt)).ToListAsync();
    }

    public async Task<ServiceResult> GetEventsAsync(int id, int companyId, int userId, bool isDeveloper)
    {
        if (!await Visible(companyId, userId, isDeveloper).AnyAsync(a => a.Id == id))
            return ServiceResult.NotFound();

        var events = await db.ArticleAssignmentEvents.AsNoTracking()
            .Where(e => e.AssignmentId == id && e.CompanyId == companyId)
            .OrderBy(e => e.OccurredAt)
            .Select(e => new { e.Id, e.Kind, e.Quantity, e.OccurredAt, e.Observation, e.ActorUserId, e.MovementId })
            .ToListAsync();
        return ServiceResult.Ok(events);
    }

    public async Task<object> GetRecipientsAsync(int companyId, int userId, string? query)
    {
        var users = db.Users.AsNoTracking().Where(u => u.CompanyId == companyId && u.Id != userId);
        if (!string.IsNullOrWhiteSpace(query))
            users = users.Where(u => u.Username != null && EF.Functions.ILike(u.Username, "%" + query.Trim() + "%"));

        return await users.OrderBy(u => u.Username)
            .Take(30)
            .Select(u => new { id = u.Id, name = u.Username })
            .ToListAsync();
    }

    public async Task<ServiceResult> AssignAsync(AssignRequest request, int companyId, int userId, bool isDeveloper)
    {
        if (request.OperationKey == Guid.Empty || request.Quantity <= 0 ||
            string.IsNullOrWhiteSpace(request.RecipientName))
            return ServiceResult.BadRequest("Artículo, cantidad, destinatario y operación son obligatorios.");

        var prior = await db.ArticleAssignments.AsNoTracking()
            .FirstOrDefaultAsync(a => a.OperationKey == request.OperationKey);
        if (prior != null)
            return prior.CompanyId == companyId && prior.AssignedByUserId == userId
                ? ServiceResult.Ok(new { id = prior.Id, reused = true })
                : ServiceResult.Conflict("Operación duplicada.");

        if (request.RecipientUserId is int recipientId &&
            !await db.Users.AnyAsync(u => u.Id == recipientId && u.CompanyId == companyId && u.Id != userId))
            return ServiceResult.BadRequest("El usuario destinatario no pertenece a tu empresa.");

        await using var transaction = await db.Database.BeginTransactionAsync();
        var article = await locks.LockArticleAsync(request.ArticleId, companyId);
        if (article == null || !article.IsActive)
            return ServiceResult.NotFound("Artículo no encontrado o inactivo.");

        if (!await db.Inventories.AnyAsync(i => i.Id == article.InventoryId && i.CompanyId == companyId && (i.UserId == userId || isDeveloper)))
            return ServiceResult.Forbid();

        if (article.Tracking.ToString() == "Serialized" && request.Quantity != decimal.Truncate(request.Quantity))
            return ServiceResult.BadRequest("La cantidad serializada debe ser entera.");

        var detailIds = request.DetailIds ?? [];
        if (article.Tracking.ToString() == "Serialized")
        {
            if (detailIds.Count != (int)request.Quantity || detailIds.Distinct().Count() != detailIds.Count)
                return ServiceResult.BadRequest("Selecciona exactamente una serie distinta por unidad asignada.");

            var reservedUnitIds = (await inventoryReservations
                .GetActiveReservedUnitIdsAsync(article.Id, companyId)).ToArray();
            var available = await db.Set<ArticleDetails>().CountAsync(d => d.ArticleId == article.Id && d.IsActive &&
                detailIds.Contains(d.Id) && !reservedUnitIds.Contains(d.Id) &&
                !db.ArticleUnitOperations.Any(op => op.ArticleDetailId == d.Id && !op.IsReversed));
            if (available != detailIds.Count)
                return ServiceResult.Conflict("Una de las series ya está vendida o asignada.");
        }
        else if (detailIds.Count > 0)
        {
            return ServiceResult.BadRequest("Este artículo no usa series.");
        }

        var warehouseId = await ResolveWarehouseIdAsync(article, request.WarehouseId);
        if (!warehouseId.HasValue)
            return ServiceResult.BadRequest("El almacén indicado no existe, está inactivo o no pertenece al inventario del artículo.");

        // La disponibilidad debe calcularse en el mismo almacén del que se descontará stock.
        // GetAvailableQuantityAsync usa el almacén predeterminado y no es válido cuando se elige otro.
        var warehouseStock = await db.WarehouseStocks.AsNoTracking()
            .Where(x => x.CompanyId == companyId && x.WarehouseId == warehouseId.Value && x.ArticleId == article.Id)
            .Select(x => (decimal?)x.Quantity)
            .SingleOrDefaultAsync() ?? 0m;
        var reservedInWarehouse = await db.InventoryReservations.AsNoTracking()
            .Where(x => x.CompanyId == companyId && x.ArticleId == article.Id &&
                x.WarehouseId == warehouseId.Value && x.Status == InventoryAPI.Models.Payments.InventoryReservationStatus.Active)
            .SumAsync(x => (decimal?)x.Quantity) ?? 0m;
        if (warehouseStock - reservedInWarehouse < request.Quantity)
            return ServiceResult.Conflict("Stock disponible insuficiente en el almacén seleccionado; parte del inventario está reservado para un cobro pendiente.");

        if (article.Tracking.ToString() == "Serialized" &&
            await db.Set<ArticleDetails>().CountAsync(d => d.ArticleId == article.Id &&
                d.IsActive && detailIds.Contains(d.Id) && d.WarehouseId == warehouseId.Value &&
                !db.ArticleUnitOperations.Any(op => op.CompanyId == companyId &&
                    op.ArticleId == article.Id && op.ArticleDetailId == d.Id && !op.IsReversed) &&
                !db.InventoryReservations.Any(r => r.CompanyId == companyId &&
                    r.ArticleId == article.Id && r.ArticleDetailId == d.Id &&
                    r.Status == InventoryAPI.Models.Payments.InventoryReservationStatus.Active)) != detailIds.Count)
            return ServiceResult.Conflict("Una de las series no se encuentra disponible en el almacén seleccionado.");

        InventoryLotSaleAllocator.AllocationResult? lotAllocation = null;
        if (article.Tracking.ToString() != "Serialized")
        {
            lotAllocation = await InventoryLotSaleAllocator.AllocateAsync(
                db, article, warehouseId.Value, request.Quantity);
            if (!lotAllocation.Success)
                return ServiceResult.Conflict(lotAllocation.Error ?? "No se pudo asignar stock por lote.");
        }

        if (!await ApplyWarehouseDeltaAsync(article, warehouseId.Value, -request.Quantity))
            return ServiceResult.Conflict("Stock insuficiente en el almacén seleccionado.");

        article.Stock -= request.Quantity;
        article.ModificationDate = DateTime.UtcNow;

        var assignment = new ArticleAssignment
        {
            OperationKey = request.OperationKey,
            CompanyId = companyId,
            InventoryId = article.InventoryId,
            ArticleId = article.Id,
            RecipientUserId = request.RecipientUserId,
            RecipientName = request.RecipientName.Trim(),
            AssignedByUserId = userId,
            Quantity = request.Quantity,
            Observation = request.Observation?.Trim(),
            AssignedAt = DateTime.UtcNow
        };

        var employeeId = await db.Employees
            .Where(e => e.CompanyId == companyId && e.UserId == userId)
            .Select(e => (int?)e.Id)
            .FirstOrDefaultAsync();

        var movement = new Movement
        {
            ArticleId = article.Id,
            CompanyId = companyId,
            EmployeeId = employeeId,
            ActionId = 3,
            MovementDate = DateTime.UtcNow,
            Amount = request.Quantity,
            Recipient = assignment.RecipientName,
            Observation = $"Entrega de custodia. {request.Observation}".Trim(),
            SalePrice = 0m,
            WarehouseId = warehouseId.Value
        };

        db.ArticleAssignments.Add(assignment);
        db.Movements.Add(movement);
        await db.SaveChangesAsync();

        if (lotAllocation?.IsLotTracked == true)
        {
            foreach (var slice in lotAllocation.Slices)
            {
                db.MovementLotAllocations.Add(new MovementLotAllocation
                {
                    CompanyId = companyId,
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

        foreach (var detailId in detailIds)
        {
            db.ArticleUnitOperations.Add(new ArticleUnitOperation
            {
                CompanyId = companyId,
                ArticleId = article.Id,
                ArticleDetailId = detailId,
                AssignmentId = assignment.Id,
                CreatedAt = DateTime.UtcNow
            });
            var detail = await db.Set<ArticleDetails>().FirstAsync(d => d.Id == detailId && d.ArticleId == article.Id);
            detail.WarehouseId = null;
        }

        db.ArticleAssignmentEvents.Add(new ArticleAssignmentEvent
        {
            AssignmentId = assignment.Id,
            CompanyId = companyId,
            ActorUserId = userId,
            Kind = "Entrega",
            Quantity = request.Quantity,
            OccurredAt = DateTime.UtcNow,
            MovementId = movement.Id,
            Observation = request.Observation,
            OperationKey = request.OperationKey
        });

        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return ServiceResult.Created(new CreatedAssignmentResponse(assignment.Id));
    }

    public async Task<ServiceResult> UploadEvidenceAsync(int id, IFormFile file, int companyId, int userId, CancellationToken ct)
    {
        var assignment = await db.ArticleAssignments.FirstOrDefaultAsync(a => a.Id == id && a.CompanyId == companyId, ct);
        if (assignment is null) return ServiceResult.NotFound();
        if (assignment.AssignedByUserId != userId) return ServiceResult.Forbid();
        if (file.Length is <= 0 or > 8_000_000)
            return ServiceResult.BadRequest("Imagen inválida (máx. 8 MB).");

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp") || !await IsValidEvidenceAsync(file, ext, ct))
            return ServiceResult.BadRequest("Solo se aceptan imágenes JPG, PNG o WEBP válidas.");
        if (!storage.IsConfigured)
            return ServiceResult.ServiceUnavailable("Almacenamiento privado no configurado en la API.");

        var previous = assignment.EvidencePath;
        string? uploaded = null;
        try
        {
            var key = PrivateMediaStorage.NewKey(companyId, "assignments", id, "evidence", ext);
            var mime = ext switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
            uploaded = await storage.UploadAsync(key, file, mime, ct);
            assignment.EvidencePath = uploaded;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "No se pudo almacenar la evidencia privada de la custodia {AssignmentId}", id);
            if (uploaded is not null)
            {
                try { await storage.DeleteAsync(uploaded, CancellationToken.None); }
                catch (Exception cleanupError) { logger.LogWarning(cleanupError, "Objeto de evidencia huérfano pendiente de limpieza"); }
            }
            return ServiceResult.BadGateway("No se pudo guardar la evidencia en almacenamiento privado.");
        }

        if (PrivateMediaStorage.IsCloudReference(previous))
        {
            try { await storage.DeleteAsync(previous!, CancellationToken.None); }
            catch (Exception ex) { logger.LogWarning(ex, "No se pudo eliminar evidencia reemplazada {AssignmentId}", id); }
        }

        return ServiceResult.Ok(new { evidence = true });
    }

    public async Task<MediaFileResult> GetEvidenceAsync(int id, int companyId, int userId, bool isDeveloper, CancellationToken ct)
    {
        var assignment = await Visible(companyId, userId, isDeveloper).FirstOrDefaultAsync(a => a.Id == id, ct);
        if (assignment is null || string.IsNullOrWhiteSpace(assignment.EvidencePath))
            return new MediaFileResult(ServiceResult.NotFound());

        var reference = assignment.EvidencePath;
        if (PrivateMediaStorage.IsCloudReference(reference))
        {
            if (!storage.IsConfigured)
                return new MediaFileResult(ServiceResult.ServiceUnavailable("Almacenamiento privado no configurado en la API."));
            try
            {
                var remote = await storage.DownloadAsync(reference, ct);
                if (remote is null) return new MediaFileResult(ServiceResult.NotFound());
                var ext = Path.GetExtension(reference).ToLowerInvariant();
                var type = ext switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
                return new MediaFileResult(null, Bytes: remote.Value.Content, ContentType: type);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "No se pudo consultar la evidencia remota {AssignmentId}", id);
                return new MediaFileResult(ServiceResult.BadGateway("No se pudo recuperar la evidencia privada."));
            }
        }

        var root = Path.GetFullPath(Path.Combine(environment.ContentRootPath, "PrivateFiles", "assignments"));
        var full = Path.GetFullPath(Path.Combine(root, reference.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(full))
            return new MediaFileResult(ServiceResult.NotFound());

        var extension = Path.GetExtension(full).ToLowerInvariant();
        var mimeType = extension switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
        return new MediaFileResult(null, PhysicalPath: full, ContentType: mimeType);
    }

    public async Task<ServiceResult> ReturnAsync(int id, ReturnRequest request, int companyId, int userId, bool isDeveloper)
    {
        if (request.OperationKey == Guid.Empty || request.Quantity <= 0)
            return ServiceResult.BadRequest("Cantidad y clave de operación son obligatorias.");

        var old = await db.ArticleAssignmentEvents.AsNoTracking()
            .FirstOrDefaultAsync(e => e.OperationKey == request.OperationKey);
        if (old != null)
            return old.CompanyId == companyId && old.AssignmentId == id
                ? ServiceResult.Ok(new { reused = true })
                : ServiceResult.Conflict("Operación duplicada.");

        await using var transaction = await db.Database.BeginTransactionAsync();
        var assignment = await locks.LockAssignmentAsync(id, companyId);
        if (assignment is null) return ServiceResult.NotFound();

        var owns = isDeveloper || assignment.AssignedByUserId == userId ||
            await db.Inventories.AnyAsync(i => i.Id == assignment.InventoryId && i.UserId == userId && i.CompanyId == companyId);
        if (!owns && assignment.RecipientUserId != userId)
            return ServiceResult.Forbid();

        if (assignment.Quantity - assignment.ReturnedQuantity < request.Quantity)
            return ServiceResult.Conflict("La devolución supera el saldo pendiente.");

        var article = await locks.LockArticleAsync(assignment.ArticleId, companyId);
        if (article is null)
            return ServiceResult.NotFound("Artículo original no encontrado.");

        var returningIds = request.DetailIds ?? [];
        var returnedUnits = new List<ArticleUnitOperation>();
        if (article.Tracking.ToString() == "Serialized")
        {
            if (returningIds.Count != (int)request.Quantity || returningIds.Distinct().Count() != returningIds.Count)
                return ServiceResult.BadRequest("Selecciona una serie por cada unidad devuelta.");

            returnedUnits = await db.ArticleUnitOperations
                .Where(u => u.AssignmentId == id && !u.IsReversed && returningIds.Contains(u.ArticleDetailId))
                .ToListAsync();
            if (returnedUnits.Count != returningIds.Count)
                return ServiceResult.Conflict("Una serie no pertenece a esta custodia o ya fue devuelta.");

            foreach (var unit in returnedUnits)
            {
                unit.IsReversed = true;
                unit.ReversedAt = DateTime.UtcNow;
            }
        }
        else if (returningIds.Count > 0)
        {
            return ServiceResult.BadRequest("Artículo sin series.");
        }

        var deliveryMovementId = await db.ArticleAssignmentEvents.AsNoTracking()
            .Where(e => e.AssignmentId == assignment.Id && e.CompanyId == companyId && e.Kind == "Entrega")
            .OrderBy(e => e.OccurredAt)
            .Select(e => (int?)e.MovementId)
            .FirstOrDefaultAsync();
        var deliveryWarehouseId = deliveryMovementId.HasValue
            ? await db.Movements.Where(m => m.Id == deliveryMovementId.Value && m.CompanyId == companyId)
                .Select(m => m.WarehouseId).FirstOrDefaultAsync()
            : null;
        var warehouseId = await ResolveWarehouseIdAsync(article, deliveryWarehouseId);
        if (article.Tracking.ToString() == "Serialized")
        {
            foreach (var unit in returnedUnits)
            {
                var detail = await db.Set<ArticleDetails>().FirstAsync(d => d.Id == unit.ArticleDetailId && d.ArticleId == article.Id);
                detail.WarehouseId = warehouseId;
            }
        }
        if (!warehouseId.HasValue)
            return ServiceResult.Conflict("No existe un almacén activo válido para registrar la devolución.");

        var returnLotAllocations = new List<MovementLotAllocation>();
        var originalLotAllocations = deliveryMovementId.HasValue
            ? await db.MovementLotAllocations
                .Where(x => x.CompanyId == companyId && x.MovementId == deliveryMovementId.Value && x.Effect == "Issue")
                .OrderBy(x => x.InventoryLotId)
                .ToListAsync()
            : [];
        var hasLotsInWarehouse = await db.InventoryLots.AnyAsync(x =>
            x.CompanyId == companyId && x.WarehouseId == warehouseId.Value && x.ArticleId == article.Id);

        if (originalLotAllocations.Count == 0 && hasLotsInWarehouse)
            return ServiceResult.Conflict("La entrega original no tiene trazabilidad de lotes. No se puede registrar la devolución automáticamente; requiere conciliación.");

        if (originalLotAllocations.Count > 0)
        {
            var previousReturnMovementIds = await db.ArticleAssignmentEvents.AsNoTracking()
                .Where(e => e.CompanyId == companyId && e.AssignmentId == assignment.Id && e.Kind == "Devolucion")
                .Select(e => e.MovementId)
                .ToListAsync();
            var restoredByLot = previousReturnMovementIds.Count == 0
                ? new Dictionary<int, decimal>()
                : await db.MovementLotAllocations.AsNoTracking()
                    .Where(x => x.CompanyId == companyId && previousReturnMovementIds.Contains(x.MovementId) && x.Effect == "Restore")
                    .GroupBy(x => x.InventoryLotId)
                    .Select(g => new { LotId = g.Key, Quantity = g.Sum(x => x.Quantity) })
                    .ToDictionaryAsync(x => x.LotId, x => x.Quantity);

            var quantityRemaining = request.Quantity;
            foreach (var originalAllocation in originalLotAllocations)
            {
                if (quantityRemaining <= 0m) break;
                var alreadyRestored = restoredByLot.GetValueOrDefault(originalAllocation.InventoryLotId);
                var stillReturnable = originalAllocation.Quantity - alreadyRestored;
                if (stillReturnable <= 0m) continue;

                InventoryLot? lot;
                if (string.Equals(db.Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal))
                {
                    lot = await db.InventoryLots.FromSqlInterpolated($"""
                        SELECT * FROM "InventoryLots" WHERE "Id" = {originalAllocation.InventoryLotId} FOR UPDATE
                        """).SingleOrDefaultAsync();
                }
                else
                {
                    lot = await db.InventoryLots.SingleOrDefaultAsync(x => x.Id == originalAllocation.InventoryLotId);
                }

                if (lot is null || lot.CompanyId != companyId ||
                    lot.WarehouseId != warehouseId.Value || lot.ArticleId != article.Id)
                    return ServiceResult.Conflict("No se puede devolver: uno de los lotes originales ya no existe o cambió de almacén.");

                var take = Math.Min(stillReturnable, quantityRemaining);
                if (lot.AvailableQuantity + take > lot.ReceivedQuantity)
                    return ServiceResult.Conflict("El saldo actual del lote no permite acreditar toda la devolución.");

                lot.AvailableQuantity += take;
                returnLotAllocations.Add(new MovementLotAllocation
                {
                    CompanyId = companyId,
                    WarehouseId = warehouseId.Value,
                    InventoryLotId = lot.Id,
                    LotCodeSnapshot = originalAllocation.LotCodeSnapshot,
                    ManufacturedOnSnapshot = originalAllocation.ManufacturedOnSnapshot,
                    ExpiresOnSnapshot = originalAllocation.ExpiresOnSnapshot,
                    Quantity = take,
                    Effect = "Restore"
                });
                quantityRemaining -= take;
            }

            if (quantityRemaining > 0m)
                return ServiceResult.Conflict("La cantidad devuelta supera la cantidad originalmente asignada por lote.");
        }

        if (!await ApplyWarehouseDeltaAsync(article, warehouseId.Value, request.Quantity))
            return ServiceResult.Conflict("No se pudo acreditar el stock devuelto en el almacén original.");

        article.Stock += request.Quantity;
        article.ModificationDate = DateTime.UtcNow;
        assignment.ReturnedQuantity += request.Quantity;

        var employeeId = await db.Employees
            .Where(e => e.CompanyId == companyId && e.UserId == userId)
            .Select(e => (int?)e.Id)
            .FirstOrDefaultAsync();

        var movement = new Movement
        {
            ArticleId = article.Id,
            CompanyId = companyId,
            EmployeeId = employeeId,
            ActionId = 1,
            MovementDate = DateTime.UtcNow,
            Amount = request.Quantity,
            Recipient = assignment.RecipientName,
            WarehouseId = warehouseId.Value,
            Observation = $"Devolución de custodia #{id}. {request.Observation}".Trim()
        };

        db.Movements.Add(movement);
        await db.SaveChangesAsync();

        foreach (var allocation in returnLotAllocations)
        {
            allocation.MovementId = movement.Id;
            db.MovementLotAllocations.Add(allocation);
        }

        db.ArticleAssignmentEvents.Add(new ArticleAssignmentEvent
        {
            AssignmentId = assignment.Id,
            CompanyId = companyId,
            ActorUserId = userId,
            Kind = "Devolucion",
            Quantity = request.Quantity,
            OccurredAt = DateTime.UtcNow,
            MovementId = movement.Id,
            Observation = request.Observation,
            OperationKey = request.OperationKey
        });

        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        return ServiceResult.Ok(new
        {
            assignment.Id,
            assignment.ReturnedQuantity,
            remainingQuantity = assignment.Quantity - assignment.ReturnedQuantity
        });
    }

    private async Task<int?> ResolveWarehouseIdAsync(Article article, int? requestedWarehouseId)
    {
        var query = db.Warehouses.Where(w => w.CompanyId == article.CompanyId &&
            w.InventoryId == article.InventoryId && w.IsActive);
        query = requestedWarehouseId.HasValue
            ? query.Where(w => w.Id == requestedWarehouseId.Value)
            : query.Where(w => w.IsDefault);
        return await query.Select(w => (int?)w.Id).FirstOrDefaultAsync();
    }

    private async Task<bool> ApplyWarehouseDeltaAsync(Article article, int warehouseId, decimal delta)
    {
        // Prevent the legacy Article.Stock trigger from applying this same delta to the default warehouse.
        await db.Database.ExecuteSqlRawAsync("SELECT set_config('omnistock.warehouse_stock_managed', 'on', TRUE);");
        if (delta < 0)
        {
            var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "WarehouseStocks"
                SET "Quantity" = "Quantity" + {delta}, "UpdatedAtUtc" = NOW()
                WHERE "CompanyId" = {article.CompanyId}
                  AND "WarehouseId" = {warehouseId}
                  AND "ArticleId" = {article.Id}
                  AND "Quantity" >= {-delta};
                """);
            return affected == 1;
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "WarehouseStocks" ("CompanyId", "WarehouseId", "ArticleId", "Quantity", "UpdatedAtUtc")
            VALUES ({article.CompanyId}, {warehouseId}, {article.Id}, {delta}, NOW())
            ON CONFLICT ("WarehouseId", "ArticleId")
            DO UPDATE SET "Quantity" = "WarehouseStocks"."Quantity" + EXCLUDED."Quantity",
                          "UpdatedAtUtc" = NOW();
            """);
        return true;
    }

    private static async Task<bool> IsValidEvidenceAsync(IFormFile file, string ext, CancellationToken ct)
    {
        await using var input = file.OpenReadStream();
        var magic = new byte[12];
        var read = await input.ReadAsync(magic, ct);
        var jpg = read >= 3 && magic[0] == 0xFF && magic[1] == 0xD8 && magic[2] == 0xFF;
        var png = read >= 8 && magic.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var webp = read >= 12 && System.Text.Encoding.ASCII.GetString(magic, 0, 4) == "RIFF" &&
            System.Text.Encoding.ASCII.GetString(magic, 8, 4) == "WEBP";
        return (jpg && ext is ".jpg" or ".jpeg") || (png && ext == ".png") || (webp && ext == ".webp");
    }
}