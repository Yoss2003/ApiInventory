using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Repositories;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services
{
    public class ArticleService(
        IWorkFlow workFlow,
        AppDbContext db,
        IPessimisticLockRepository locks,
        IInventoryScopeService inventoryScope,
        IInventoryReservationService inventoryReservations) : WorkContainer<Article>(workFlow), IArticleService
    {
        public async Task<List<Article>> GetVisibleArticlesAsync(int companyId, int userId, bool isDeveloper)
        {
            var permitted = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: false);
            return await db.Articles.AsNoTracking()
                .Where(a => a.CompanyId == companyId && permitted.Contains(a.InventoryId))
                .Include(a => a.Details)
                .OrderBy(a => a.Name)
                .ToListAsync();
        }

        public async Task<Article?> GetVisibleArticleByIdAsync(int id, int companyId, int userId, bool isDeveloper)
        {
            var permitted = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: false);
            return await db.Articles.AsNoTracking()
                .Include(a => a.Details)
                .FirstOrDefaultAsync(a => a.Id == id && a.CompanyId == companyId && permitted.Contains(a.InventoryId));
        }

        private async Task<string?> ValidateMasterDataAsync(Article article, int companyId, int userId, bool isDeveloper)
        {
            var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true);
            if (!await writable.ContainsAsync(article.InventoryId))
                return "No tienes permiso para modificar este almacén.";

            if (!await db.Categories.AnyAsync(c => c.Id == article.CategoryId && c.CompanyId == companyId && c.IsActive &&
                (c.InventoryId == article.InventoryId ||
                 db.Inventories.Any(i => i.Id == c.InventoryId && i.CompanyId == companyId && i.IsMaster))))
                return "La categoría no pertenece al catálogo de esta empresa o está inactiva.";

            if (article.BrandId.HasValue && !await db.Brands.AnyAsync(b =>
                b.Id == article.BrandId && b.CompanyId == companyId && b.CategoryId == article.CategoryId && b.IsActive))
                return "La marca no pertenece a esta categoría.";

            if (article.SupplierId.HasValue && !await db.Suppliers.AnyAsync(s =>
                s.Id == article.SupplierId && s.CompanyId == companyId && s.IsActive))
                return "El proveedor no pertenece a esta empresa o está inactivo.";

            async Task<bool> IsCompanyParameter(int? parameterId, string parameterType)
            {
                if (!parameterId.HasValue) return true;
                return await db.Parameters.AnyAsync(p =>
                    p.Id == parameterId && p.CompanyId == companyId &&
                    p.ParameterType.ToUpper() == parameterType.ToUpper() &&
                    (p.InventoryId == 0 || db.Inventories.Any(i =>
                        i.Id == p.InventoryId && i.CompanyId == companyId && i.IsMaster)));
            }

            if (!await IsCompanyParameter(article.StatusId, "Estado"))
                return "El estado seleccionado no pertenece a los parámetros de esta empresa.";
            if (!await IsCompanyParameter(article.ConditionId, "Condicion"))
                return "La condición seleccionada no pertenece a los parámetros de esta empresa.";
            if (!await IsCompanyParameter(article.LocationId, "Ubicacion"))
                return "La ubicación seleccionada no pertenece a los parámetros de esta empresa.";

            if (string.IsNullOrWhiteSpace(article.Code) || string.IsNullOrWhiteSpace(article.Name))
                return "Código y nombre del artículo son obligatorios.";
            if (article.Stock < 0)
                return "El stock no puede ser negativo.";

            return null;
        }

        public async Task<ServiceResult> CreateArticleAsync(Article article, int companyId, int userId, bool isDeveloper)
        {
            article.CompanyId = companyId;
            article.Id = 0;
            article.RegistrationDate = DateTime.UtcNow;

            var error = await ValidateMasterDataAsync(article, companyId, userId, isDeveloper);
            if (error is not null) return ServiceResult.BadRequest(error);

            if (await db.Articles.AnyAsync(a => a.CompanyId == companyId && a.InventoryId == article.InventoryId && a.Code == article.Code && a.IsActive))
                return ServiceResult.Conflict("El código ya existe en este inventario.");

            if (article.Tracking.ToString() == "Serialized")
            {
                var units = article.Details.ToList();
                if (units.Any(d => string.IsNullOrWhiteSpace(d.SerialNumber)) ||
                    units.Select(d => d.SerialNumber.Trim().ToUpperInvariant()).Distinct().Count() != units.Count ||
                    article.Stock != units.Count)
                    return ServiceResult.BadRequest("Un artículo serializado necesita una serie distinta por cada unidad de stock inicial.");
            }

            foreach (var d in article.Details)
            {
                d.Id = 0;
                d.IsActive = true;
                d.RegistrationDate = DateTime.UtcNow;
            }

            try
            {
                if (!await CreateAsync(article))
                    return ServiceResult.BadRequest("No se pudo crear.");
                return ServiceResult.Created(article);
            }
            catch (DbUpdateException)
            {
                return ServiceResult.Conflict("No se pudo guardar: verifica referencias y códigos duplicados.");
            }
        }

        public async Task<ServiceResult> UpdateArticleAsync(int id, Article update, int companyId, int userId, bool isDeveloper)
        {
            if (id != update.Id) return ServiceResult.BadRequest("El ID no coincide.");

            update.CompanyId = companyId;
            var error = await ValidateMasterDataAsync(update, companyId, userId, isDeveloper);
            if (error is not null) return ServiceResult.BadRequest(error);

            await using var tx = await db.Database.BeginTransactionAsync();
            var current = await locks.LockArticleAsync(id, companyId);
            if (current is null) return ServiceResult.NotFound();

            await db.Entry(current).Collection(a => a.Details).LoadAsync();
            if (!await inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true).ContainsAsync(current.InventoryId))
                return ServiceResult.Forbid();
            if (!current.IsActive)
                return ServiceResult.Conflict("No se edita un artículo inactivo.");
            if (current.InventoryId != update.InventoryId || current.Tracking != update.Tracking)
                return ServiceResult.Conflict("No se puede cambiar el almacén ni el tipo de tracking de un artículo existente.");
            if (await db.Articles.AnyAsync(a => a.Id != id && a.CompanyId == companyId && a.InventoryId == current.InventoryId && a.Code == update.Code && a.IsActive))
                return ServiceResult.Conflict("El código ya está utilizado por otro artículo.");
            if (await db.ArticleAssignments.AnyAsync(a => a.ArticleId == id && a.CompanyId == companyId && a.Quantity > a.ReturnedQuantity) &&
                update.Stock != current.Stock)
                return ServiceResult.Conflict("Hay custodias vigentes: el stock se modifica con operaciones, no editando el artículo.");
            if (current.Tracking.ToString() == "Serialized" && update.Stock != current.Stock)
                return ServiceResult.Conflict("Para serializados, registra unidades en Gestión de series; no edites stock por cantidad.");

            if (current.Tracking == TrackingMode.Serialized && update.Details.Count > 0 && current.Details.Count == 1)
            {
                var reservedUnitIds = await inventoryReservations.GetActiveReservedUnitIdsAsync(id, companyId);
                if (reservedUnitIds.Contains(current.Details.First().Id))
                    return ServiceResult.Conflict("No se pueden modificar los datos de una serie reservada para un cobro pendiente.");
            }

            var stockDelta = update.Stock - current.Stock;
            var movementWarehouseId = stockDelta == 0 ? (int?)null : await ResolveMovementWarehouseIdAsync(current);
            if (stockDelta != 0 && movementWarehouseId == -1)
                return ServiceResult.Conflict("El inventario no tiene un almacén principal activo para registrar el ajuste.");
            InventoryLotSaleAllocator.AllocationResult? lotAllocation = null;
            var hasLotLedger = movementWarehouseId.HasValue &&
                await db.InventoryLots.AnyAsync(x => x.CompanyId == companyId &&
                    x.WarehouseId == movementWarehouseId.Value && x.ArticleId == id);

            if (stockDelta < 0)
            {
                decimal? availableQuantity;
                if (movementWarehouseId.HasValue)
                {
                    var warehouseStock = await db.WarehouseStocks.AsNoTracking()
                        .Where(x => x.CompanyId == companyId &&
                            x.WarehouseId == movementWarehouseId.Value && x.ArticleId == id)
                        .Select(x => (decimal?)x.Quantity)
                        .SingleOrDefaultAsync() ?? 0m;
                    var reservedInWarehouse = await db.InventoryReservations.AsNoTracking()
                        .Where(x => x.CompanyId == companyId && x.ArticleId == id &&
                            x.WarehouseId == movementWarehouseId.Value &&
                            x.Status == InventoryAPI.Models.Payments.InventoryReservationStatus.Active)
                        .SumAsync(x => (decimal?)x.Quantity) ?? 0m;
                    availableQuantity = Math.Max(0m, warehouseStock - reservedInWarehouse);
                }
                else
                {
                    availableQuantity = await inventoryReservations.GetAvailableQuantityAsync(id, companyId);
                }

                if (!availableQuantity.HasValue || -stockDelta > availableQuantity.Value)
                    return ServiceResult.Conflict("No se puede reducir el stock por debajo de las existencias disponibles del almacén predeterminado ni de las cantidades reservadas.");

                if (movementWarehouseId.HasValue)
                {
                    lotAllocation = await InventoryLotSaleAllocator.AllocateAsync(
                        db, current, movementWarehouseId.Value, -stockDelta);
                    if (!lotAllocation.Success)
                        return ServiceResult.Conflict(lotAllocation.Error ??
                            "Los lotes vigentes no cubren la reducción solicitada.");
                    hasLotLedger = lotAllocation.IsLotTracked;
                }
            }
            current.Name = update.Name.Trim();
            current.Code = update.Code.Trim();
            current.Barcode = update.Barcode;
            current.Model = update.Model;
            current.Presentation = update.Presentation;
            current.SerialNumber = update.SerialNumber;
            current.CategoryId = update.CategoryId;
            current.BrandId = update.BrandId;
            current.MeasurementUnit = update.MeasurementUnit;
            current.AcquisitionUnit = update.AcquisitionUnit;
            current.SaleUnit = update.SaleUnit;
            current.ConversionFactor = update.ConversionFactor;
            current.AcquisitionPrice = update.AcquisitionPrice;
            current.AcquisitionCurrency = update.AcquisitionCurrency;
            current.SalePrice = update.SalePrice;
            current.SaleCurrency = update.SaleCurrency;
            current.SupplierId = update.SupplierId;
            current.StatusId = update.StatusId;
            current.ConditionId = update.ConditionId;
            current.LocationId = update.LocationId;
            current.AcquisitionDate = update.AcquisitionDate;
            current.UsefulLifeMonths = update.UsefulLifeMonths;
            current.WarrantyEndDate = update.WarrantyEndDate;
            current.Observation = update.Observation;
            current.Characteristics = update.Characteristics;
            current.ModificationDate = DateTime.UtcNow;

            if (current.Tracking.ToString() == "Serialized" && update.Details.Count > 0 && current.Details.Count == 1)
            {
                var from = update.Details.First();
                var to = current.Details.First();
                to.SerialNumber = from.SerialNumber;
                to.Attr1 = from.Attr1;
                to.Attr2 = from.Attr2;
                to.Attr3 = from.Attr3;
                to.Attr4 = from.Attr4;
                to.Attr5 = from.Attr5;
                to.Attr6 = from.Attr6;
            }

            Movement? stockMovement = null;
            if (stockDelta != 0)
            {
                stockMovement = new Movement
                {
                    ArticleId = id,
                    CompanyId = companyId,
                    WarehouseId = movementWarehouseId,
                    MovementDate = DateTime.UtcNow,
                    ActionId = stockDelta > 0 ? 1 : 2,
                    Amount = Math.Abs(stockDelta),
                    Observation = "Ajuste de stock desde edición de artículo"
                };
                db.Movements.Add(stockMovement);
            }

            if (stockDelta != 0)
            {
                var stockResult = await WarehouseSaleStockWriter.ApplyDeltaAsync(
                    db, current, stockDelta, movementWarehouseId);
                if (!stockResult.Success)
                    return ServiceResult.Conflict(stockResult.Error ?? "No se pudo aplicar el ajuste de stock.");
            }

            await db.SaveChangesAsync();

            // Cuando el artículo ya utiliza lotes, el ajuste manual también debe
            // modificar el libro de lotes y dejar la asignación enlazada al movimiento.
            // Los ajustes positivos sin datos de proveedor/fechas generan un lote
            // identificable y explícitamente sin fechas conocidas.
            if (stockMovement is not null && movementWarehouseId.HasValue && hasLotLedger)
            {
                if (stockDelta > 0)
                {
                    var lotCode = $"ADJ-{stockMovement.Id}";
                    var lot = new InventoryLot
                    {
                        CompanyId = companyId,
                        WarehouseId = movementWarehouseId.Value,
                        ArticleId = id,
                        LotCode = lotCode,
                        ReceivedQuantity = stockDelta,
                        AvailableQuantity = stockDelta,
                        CreatedAtUtc = stockMovement.MovementDate
                    };
                    db.InventoryLots.Add(lot);
                    await db.SaveChangesAsync();

                    db.MovementLotAllocations.Add(new MovementLotAllocation
                    {
                        CompanyId = companyId,
                        MovementId = stockMovement.Id,
                        WarehouseId = movementWarehouseId.Value,
                        InventoryLotId = lot.Id,
                        LotCodeSnapshot = lot.LotCode,
                        Quantity = stockDelta,
                        Effect = "Receipt"
                    });
                }
                else if (lotAllocation?.IsLotTracked == true)
                {
                    foreach (var slice in lotAllocation.Slices)
                    {
                        db.MovementLotAllocations.Add(new MovementLotAllocation
                        {
                            CompanyId = companyId,
                            MovementId = stockMovement.Id,
                            WarehouseId = movementWarehouseId.Value,
                            InventoryLotId = slice.Lot.Id,
                            LotCodeSnapshot = slice.Lot.LotCode,
                            ManufacturedOnSnapshot = slice.Lot.ManufacturedOn,
                            ExpiresOnSnapshot = slice.Lot.ExpiresOn,
                            Quantity = slice.Quantity,
                            Effect = "Issue"
                        });
                    }
                }

                await db.SaveChangesAsync();
            }

            await tx.CommitAsync();
            return ServiceResult.NoContent();
        }

        public async Task<ServiceResult> DeactivateArticleAsync(int id, int companyId, int userId, bool isDeveloper)
        {
            var article = await db.Articles.FirstOrDefaultAsync(a => a.Id == id && a.CompanyId == companyId);
            if (article is null) return ServiceResult.NotFound();
            if (!await inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true).ContainsAsync(article.InventoryId))
                return ServiceResult.Forbid();
            if (!article.IsActive) return ServiceResult.NoContent();

            if (article.Stock != 0 ||
                await db.Movements.AnyAsync(m => m.ArticleId == id) ||
                await db.SaleDetails.AnyAsync(d => d.ArticleId == id) ||
                await db.ArticleAssignments.AnyAsync(a => a.ArticleId == id && a.CompanyId == companyId && a.Quantity > a.ReturnedQuantity))
                return ServiceResult.Conflict("Primero agota el stock y cierra las asignaciones pendientes.");

            article.IsActive = false;
            article.ModificationDate = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return ServiceResult.NoContent();
        }

        private async Task<int?> ResolveMovementWarehouseIdAsync(Article article)
        {
            var inventory = await db.Inventories.AsNoTracking()
                .Where(x => x.Id == article.InventoryId && x.CompanyId == article.CompanyId)
                .Select(x => new { x.Id, x.IsMaster })
                .FirstOrDefaultAsync();
            if (inventory is null) return -1;
            if (inventory.IsMaster) return null;

            var warehouseId = await db.Warehouses.AsNoTracking()
                .Where(x => x.CompanyId == article.CompanyId && x.InventoryId == article.InventoryId && x.IsDefault && x.IsActive)
                .Select(x => (int?)x.Id)
                .FirstOrDefaultAsync();
            return warehouseId ?? -1;
        }

        public async Task<ServiceResult> GetInventoryStockCountAsync(int inventoryId, int companyId, int userId, bool isDeveloper)
        {
            if (!await inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: false).ContainsAsync(inventoryId))
                return ServiceResult.Forbid();

            var total = await db.Articles
                .Where(a => a.InventoryId == inventoryId && a.CompanyId == companyId && a.IsActive)
                .SumAsync(a => a.Stock);
            return ServiceResult.Ok(total);
        }

        public async Task<Article?> GetVisibleArticleByBarcodeAsync(string barcode, int companyId, int userId, bool isDeveloper)
        {
            var permitted = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: false);
            return await db.Articles.AsNoTracking()
                .FirstOrDefaultAsync(a => a.CompanyId == companyId && permitted.Contains(a.InventoryId) && a.Barcode == barcode && a.IsActive);
        }

        public async Task<ServiceResult> AddDetailAuthorizedAsync(ArticleDetails detail, int companyId, int userId, bool isDeveloper)
        {
            var article = await db.Articles.AsNoTracking().FirstOrDefaultAsync(a => a.Id == detail.ArticleId && a.CompanyId == companyId);
            if (article is null) return ServiceResult.NotFound();
            if (!await inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true).ContainsAsync(article.InventoryId))
                return ServiceResult.Forbid();
            if (article.Tracking.ToString() == "Serialized")
                return ServiceResult.Conflict("Registra unidades con POST /api/serial-units/{articleId}, que también crea el movimiento.");

            var result = await AddDetailAsync(detail);
            return result.Success
                ? ServiceResult.Ok(new { newId = detail.Id })
                : ServiceResult.BadRequest(result.ErrorMessage);
        }

        public async Task<ServiceResult> UpdateDetailAuthorizedAsync(int id, ArticleDetails detail, int companyId, int userId, bool isDeveloper)
        {
            var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true);
            if (id != detail.Id || !await db.Articles.AnyAsync(a => a.Id == detail.ArticleId && a.CompanyId == companyId && writable.Contains(a.InventoryId)))
                return ServiceResult.BadRequest("Detalle inválido o sin permiso.");

            var updated = await UpdateDetailAsync(detail);
            return updated
                ? ServiceResult.NoContent()
                : ServiceResult.Conflict("La unidad está reservada, no existe o no se pudo actualizar.");
        }

        public async Task<ServiceResult> DeleteDetailAuthorizedAsync(int id, int companyId, int userId, bool isDeveloper)
        {
            var detail = await db.Set<ArticleDetails>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            var writable = inventoryScope.GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite: true);
            if (detail is null || !await db.Articles.AnyAsync(a =>
                a.Id == detail.ArticleId && a.CompanyId == companyId && writable.Contains(a.InventoryId)))
                return ServiceResult.NotFound();

            var deleted = await DeleteDetailSafelyAsync(id, companyId);
            return deleted.Status switch
            {
                ServiceStatus.NoContent => ServiceResult.NoContent(),
                ServiceStatus.NotFound => ServiceResult.NotFound(),
                _ => ServiceResult.Conflict(deleted.Error ?? "No se pudo eliminar la unidad.")
            };
        }

        public override async Task<bool> CreateAsync(Article article)
        {
            var movementWarehouseId = await ResolveMovementWarehouseIdAsync(article);
            if (movementWarehouseId == -1)
                throw new InvalidOperationException("El inventario no tiene un almacén principal activo para registrar el stock inicial.");

            var openingStock = article.Stock;

            // Initial serialized units and their opening balance must point to the same warehouse.
            if (article.Tracking == TrackingMode.Serialized)
            {
                foreach (var detail in article.Details)
                    detail.WarehouseId = movementWarehouseId;
            }

            // Insert with zero stock so the legacy bridge trigger cannot double-apply
            // the opening balance. The managed writer applies it after the article has an ID.
            article.Stock = 0m;

            await _workFlow.BeginTransactionAsync();

            try
            {
                await _workFlow.Repository<Article>().AddAsync(article);
                await _workFlow.CompleteAsync();

                var stockResult = await WarehouseSaleStockWriter.ApplyDeltaAsync(
                    db, article, openingStock, movementWarehouseId);
                if (!stockResult.Success)
                    throw new InvalidOperationException(stockResult.Error ?? "No se pudo registrar el stock inicial.");

                var nuevoMovimiento = new Movement
                {
                    ArticleId = article.Id,
                    EmployeeId = article.LoggedUserId,
                    WarehouseId = movementWarehouseId,
                    ActionId = 1,
                    MovementDate = DateTime.UtcNow,
                    Observation = "Registro inicial del producto en almacén",
                    Amount = openingStock,
                    SalePrice = article.SalePrice ?? 0m,
                    CompanyId = article.CompanyId
                };
                await _workFlow.Repository<Movement>().AddAsync(nuevoMovimiento);

                string nombreUsuario = string.IsNullOrWhiteSpace(article.LoggedUserFullName)
                    ? "Usuario Desconocido"
                    : article.LoggedUserFullName;

                var nuevoLog = new HistoryLog
                {
                    LogDate = DateTime.UtcNow,
                    Username = nombreUsuario,
                    ModuleName = "Inventario",
                    ActionName = "Creación",
                    Detail = $"Producto \"{article.Name}\" agregado por \"{nombreUsuario}\" el \"{DateTime.Now:dd/MM/yyyy HH:mm}\"",
                    CompanyId = article.CompanyId
                };
                await _workFlow.Repository<HistoryLog>().AddAsync(nuevoLog);

                await _workFlow.CompleteAsync();
                await _workFlow.CommitTransactionAsync();

                return true;
            }
            catch (Exception)
            {
                await _workFlow.RollbackTransactionAsync();
                throw;
            }
        }

        public async Task<int> GetArticleCountByInventoryIdAsync(int inventoryId)
        {
            var articles = await _workFlow.Repository<Article>().FindAsync(a => a.InventoryId == inventoryId);
            return (int)articles.Sum(a => a.Stock);
        }

        public async Task<Article?> GetArticleByBarcodeAsync(string barcode)
        {
            var articles = await _workFlow.Repository<Article>().FindAsync(a => a.Barcode == barcode);
            return articles.FirstOrDefault();
        }

        public async Task<(bool Success, string ErrorMessage)> AddDetailAsync(ArticleDetails detail)
        {
            await _workFlow.BeginTransactionAsync();
            try
            {
                await _workFlow.Repository<ArticleDetails>().AddAsync(detail);

                var padre = await _workFlow.Repository<Article>().GetByIdAsync(detail.ArticleId);
                if (padre?.Tracking == TrackingMode.Serialized)
                    throw new InvalidOperationException("Las unidades serializadas deben registrarse mediante el servicio de series.");

                await _workFlow.CompleteAsync();
                await _workFlow.CommitTransactionAsync();

                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                await _workFlow.RollbackTransactionAsync();
                string msg = ex.InnerException != null ? ex.InnerException.Message : ex.Message;
                return (false, msg);
            }
        }

        public async Task<bool> UpdateDetailAsync(ArticleDetails detail)
        {
            if (detail is null || detail.Id <= 0 || string.IsNullOrWhiteSpace(detail.SerialNumber))
                return false;

            await using var transaction = await db.Database.BeginTransactionAsync();
            var existing = await db.Set<ArticleDetails>().AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == detail.Id);
            if (existing is null) return false;

            var article = await db.Articles.AsNoTracking()
                .Where(x => x.Id == existing.ArticleId)
                .Select(x => new { x.CompanyId })
                .SingleOrDefaultAsync();
            if (article is null) return false;

            if (await locks.LockArticleAsync(existing.ArticleId, article.CompanyId) is null)
                return false;

            var reservedUnitIds = await inventoryReservations
                .GetActiveReservedUnitIdsAsync(existing.ArticleId, article.CompanyId);
            if (reservedUnitIds.Contains(existing.Id))
                return false;

            var tracked = await db.Set<ArticleDetails>()
                .FirstOrDefaultAsync(x => x.Id == existing.Id && x.ArticleId == existing.ArticleId);
            if (tracked is null) return false;

            tracked.SerialNumber = detail.SerialNumber.Trim();
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return true;
        }

        public async Task<bool> DeleteDetailAsync(int id)
        {
            var result = await DeleteDetailSafelyAsync(id, null);
            return result.Status == ServiceStatus.NoContent;
        }

        private async Task<ServiceResult> DeleteDetailSafelyAsync(int id, int? requiredCompanyId)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var existing = await db.Set<ArticleDetails>().AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id);
            if (existing is null) return ServiceResult.NotFound();

            var articleInfo = await db.Articles.AsNoTracking()
                .Where(x => x.Id == existing.ArticleId)
                .Select(x => new { x.CompanyId })
                .SingleOrDefaultAsync();
            if (articleInfo is null || (requiredCompanyId.HasValue && articleInfo.CompanyId != requiredCompanyId.Value))
                return ServiceResult.NotFound();

            var article = await locks.LockArticleAsync(existing.ArticleId, articleInfo.CompanyId);
            if (article is null) return ServiceResult.NotFound();

            var reservedUnitIds = await inventoryReservations
                .GetActiveReservedUnitIdsAsync(existing.ArticleId, articleInfo.CompanyId);
            if (reservedUnitIds.Contains(id))
                return ServiceResult.Conflict("La unidad está reservada para un cobro pendiente y no puede eliminarse.");

            if (await db.ArticleUnitOperations.AnyAsync(o => o.ArticleDetailId == id))
                return ServiceResult.Conflict("La serie tiene historial de venta o asignación; no puede eliminarse.");

            var tracked = await db.Set<ArticleDetails>()
                .FirstOrDefaultAsync(x => x.Id == id && x.ArticleId == article.Id);
            if (tracked is null) return ServiceResult.NotFound();

            Movement? decommissionMovement = null;
            InventoryLotSaleAllocator.AllocationResult? lotAllocation = null;
            if (article.Tracking == TrackingMode.Serialized)
            {
                var inventoryIsMaster = await db.Inventories.AsNoTracking()
                    .Where(x => x.Id == article.InventoryId && x.CompanyId == articleInfo.CompanyId)
                    .Select(x => (bool?)x.IsMaster)
                    .SingleOrDefaultAsync();
                if (!inventoryIsMaster.HasValue)
                    return ServiceResult.NotFound();

                int? warehouseId = null;
                if (!inventoryIsMaster.Value)
                {
                    warehouseId = tracked.WarehouseId;
                    if (!warehouseId.HasValue || !await db.Warehouses.AnyAsync(x =>
                        x.Id == warehouseId.Value && x.CompanyId == articleInfo.CompanyId &&
                        x.InventoryId == article.InventoryId && x.IsActive))
                        return ServiceResult.Conflict("La unidad no está ubicada en un almacén activo.");

                    var warehouseStock = await db.WarehouseStocks.AsNoTracking()
                        .Where(x => x.CompanyId == articleInfo.CompanyId &&
                            x.WarehouseId == warehouseId.Value && x.ArticleId == article.Id)
                        .Select(x => (decimal?)x.Quantity).SingleOrDefaultAsync() ?? 0m;
                    var reserved = await db.InventoryReservations.AsNoTracking()
                        .Where(x => x.CompanyId == articleInfo.CompanyId &&
                            x.ArticleId == article.Id && x.WarehouseId == warehouseId.Value &&
                            x.Status == InventoryAPI.Models.Payments.InventoryReservationStatus.Active)
                        .SumAsync(x => (decimal?)x.Quantity) ?? 0m;
                    if (warehouseStock - reserved < 1m)
                        return ServiceResult.Conflict("No se puede retirar la unidad porque el stock del almacén está comprometido.");

                    lotAllocation = await InventoryLotSaleAllocator.AllocateAsync(
                        db, article, warehouseId.Value, 1m);
                    if (!lotAllocation.Success)
                        return ServiceResult.Conflict(lotAllocation.Error ?? "No se pudo descontar la unidad de sus lotes.");
                }
                else
                {
                    var availableQuantity = await WarehouseSaleStockWriter.GetAvailableQuantityAsync(
                        db, article);
                    if (!availableQuantity.HasValue || availableQuantity.Value < 1m)
                        return ServiceResult.Conflict("No se puede retirar la unidad porque el stock disponible está comprometido.");
                }

                var stockResult = await WarehouseSaleStockWriter.ApplyDeltaAsync(
                    db, article, -1m, warehouseId);
                if (!stockResult.Success)
                    return ServiceResult.Conflict(stockResult.Error ?? "No se pudo retirar la unidad del inventario.");

                decommissionMovement = new Movement
                {
                    ArticleId = article.Id,
                    CompanyId = articleInfo.CompanyId,
                    WarehouseId = warehouseId,
                    ActionId = 2,
                    Amount = 1m,
                    MovementDate = DateTime.UtcNow,
                    Observation = "Baja de unidad serializada: " + tracked.SerialNumber
                };
                db.Movements.Add(decommissionMovement);
            }

            tracked.IsActive = false;
            if (article.Tracking == TrackingMode.Serialized)
                tracked.WarehouseId = null;
            article.ModificationDate = DateTime.UtcNow;
            await db.SaveChangesAsync();

            if (decommissionMovement is not null && lotAllocation?.IsLotTracked == true)
            {
                foreach (var slice in lotAllocation.Slices)
                {
                    db.MovementLotAllocations.Add(new MovementLotAllocation
                    {
                        CompanyId = articleInfo.CompanyId,
                        MovementId = decommissionMovement.Id,
                        WarehouseId = decommissionMovement.WarehouseId!.Value,
                        InventoryLotId = slice.Lot.Id,
                        LotCodeSnapshot = slice.Lot.LotCode,
                        ManufacturedOnSnapshot = slice.Lot.ManufacturedOn,
                        ExpiresOnSnapshot = slice.Lot.ExpiresOn,
                        Quantity = slice.Quantity,
                        Effect = "Issue"
                    });
                }
                await db.SaveChangesAsync();
            }
            await transaction.CommitAsync();
            return ServiceResult.NoContent();
        }

    }
}