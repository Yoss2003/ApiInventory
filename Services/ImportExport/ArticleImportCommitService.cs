using System.Text.Json;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services.ImportExport;

/// <summary>
/// Confirms an analyzed article batch. All catalog and operational writes share one database
/// transaction; this service deliberately does not call business services that start transactions.
/// </summary>
public sealed class ArticleImportCommitService(
    AppDbContext db,
    IInventoryScopeService inventoryScope,
    IPessimisticLockRepository locks) : IArticleImportCommitService
{
    private const int ImportCommitLockNamespace = 20261201;
    private const int ParameterCatalogLockNamespace = 20261107;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ArticleImportCommitResult?> CommitAsync( Guid batchId, int companyId, int userId, bool isDeveloper, bool canManageMasterCatalog, CancellationToken cancellationToken = default)
    {
        if (batchId == Guid.Empty || companyId <= 0 || userId <= 0)
            return null;

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        try
        {
            var batch = await LoadBatchForUpdateAsync(batchId, companyId, userId, cancellationToken);
            if (batch is null)
                return null;

            if (!await CanWriteInventoryAsync(batch.InventoryId, companyId, userId, isDeveloper, cancellationToken))
                return null;

            if (batch.Status == ImportBatchStatuses.Committed)
                return ReadCommittedResult(batch);

            if (batch.Status != ImportBatchStatuses.PendingReview)
                throw new ArticleImportValidationException(
                    "batch_not_pending",
                    "Este lote ya no está pendiente de confirmación. Vuelve a analizar el archivo.");

            if (batch.ExpiresAtUtc <= DateTime.UtcNow)
                throw new ArticleImportValidationException(
                    "batch_expired",
                    "La vista previa venció. Vuelve a cargar el archivo para analizar los catálogos actuales.");

            var data = Deserialize<ArticleImportWorkbookData>(
                batch.NormalizedDataJson, "Los datos normalizados del lote están dañados.");
            var snapshot = Deserialize<ArticleImportBatchSnapshot>(
                batch.PreviewJson, "La vista previa del lote está dañada.");

            ValidateReadyBatch(data, snapshot);

            var inventory = await db.Inventories.AsNoTracking().FirstOrDefaultAsync(item =>
                item.Id == batch.InventoryId &&
                item.CompanyId == companyId &&
                item.IsActive &&
                !item.IsMaster,
                cancellationToken);

            if (inventory is null)
                throw new ArticleImportValidationException(
                    "inventory_unavailable",
                    "El inventario de destino ya no está activo o no pertenece a esta empresa.");

            var defaultWarehouseId = await db.Warehouses
                .Where(warehouse => warehouse.CompanyId == companyId && warehouse.InventoryId == batch.InventoryId &&
                    warehouse.IsDefault && warehouse.IsActive)
                .Select(warehouse => (int?)warehouse.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (!defaultWarehouseId.HasValue)
                throw new ArticleImportValidationException(
                    "default_warehouse_unavailable",
                    "El inventario no tiene un almacén principal activo. Configura uno antes de importar existencias.");

            var masterInventoryId = await inventoryScope.GetActiveMasterInventoryIdAsync(
                companyId, cancellationToken) ?? 0;

            var hasNewReferences = snapshot.Rows.Any(row =>
                row.References.Any(reference => reference.Status == "approved_new"));

            if (hasNewReferences && !canManageMasterCatalog)
                throw new ArticleImportValidationException(
                    "manage_catalog_permission_required",
                    "Tu permiso para administrar el catálogo maestro cambió. Actualiza la vista previa antes de confirmar.");

            // Serialize imports for a tenant and coordinate parameter creation with the
            // existing ParametersService advisory lock. Both locks are transaction-scoped.
            if (transaction is not null)
            {
                await locks.AcquireCompanyAdvisoryLockAsync(ImportCommitLockNamespace, companyId);
                if (hasNewReferences)
                    await locks.AcquireCompanyAdvisoryLockAsync(ParameterCatalogLockNamespace, companyId);
            }

            var now = DateTime.UtcNow;
            var username = await ResolveUsernameAsync(userId, companyId, isDeveloper, cancellationToken);
            var employeeId = await db.Employees.AsNoTracking()
                .Where(employee => employee.CompanyId == companyId &&
                    employee.UserId == userId && employee.IsActive)
                .Select(employee => (int?)employee.Id)
                .FirstOrDefaultAsync(cancellationToken);

            var existingCodeKeys = await db.Articles.AsNoTracking()
                .Where(article => article.CompanyId == companyId &&
                    article.InventoryId == batch.InventoryId && article.IsActive)
                .Select(article => article.Code)
                .ToListAsync(cancellationToken);

            var existingCodes = existingCodeKeys.Select(CatalogNames.Key)
                .ToHashSet(StringComparer.Ordinal);
            var batchCodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var articleRow in data.Articles)
            {
                var code = CatalogNames.Key(articleRow.Code);
                if (string.IsNullOrWhiteSpace(code) || !batchCodes.Add(code))
                    throw new ArticleImportValidationException(
                        "duplicate_code_in_batch",
                        $"El código «{articleRow.Code}» está vacío o repetido dentro del lote.");
                if (existingCodes.Contains(code))
                    throw new ArticleImportValidationException(
                        "duplicate_code",
                        $"El código «{articleRow.Code}» ya existe en el inventario. Actualiza la vista previa.");
            }

            var categoryPlansByRow = await BuildCategoryPlansAsync(
                data, snapshot, batch.InventoryId, companyId, masterInventoryId, now, username, cancellationToken);

            var units = await db.MeasurementUnits.AsNoTracking().ToListAsync(cancellationToken);
            var unitsById = units.ToDictionary(unit => unit.Id);
            var parameters = await db.Parameters.AsNoTracking()
                .Where(parameter => parameter.CompanyId == companyId &&
                    (parameter.InventoryId == 0 ||
                     (masterInventoryId > 0 && parameter.InventoryId == masterInventoryId)))
                .ToListAsync(cancellationToken);
            var parametersById = parameters.ToDictionary(parameter => parameter.Id);
            var parameterByKey = parameters
                .GroupBy(parameter => ParameterKey(parameter.ParameterType, parameter.Name), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

            var brands = await db.Brands.AsNoTracking()
                .Where(brand => brand.CompanyId == companyId && brand.IsActive)
                .ToListAsync(cancellationToken);
            var brandsById = brands.ToDictionary(brand => brand.Id);

            var suppliers = await db.Suppliers.AsNoTracking()
                .Where(supplier => supplier.CompanyId == companyId && supplier.IsActive)
                .ToListAsync(cancellationToken);
            var suppliersById = suppliers.ToDictionary(supplier => supplier.Id);

            var plannedParameters = new Dictionary<string, Parameters>(StringComparer.Ordinal);

            // Preflight every row before adding any catalog or inventory entity.
            foreach (var row in data.Articles)
            {
                var previewRow = FindPreviewRow(snapshot, row.RowNumber);
                var category = categoryPlansByRow[row.RowNumber].Category;

                var acquisitionUnit = ResolveUnit(previewRow, "acquisitionUnit", row.AcquisitionUnit, unitsById);
                var saleUnit = ResolveUnit(previewRow, "saleUnit", row.SaleUnit, unitsById);

                var allowedUnits = categoryPlansByRow[row.RowNumber].UnitIds;
                if (allowedUnits.Count > 0 &&
                    (!allowedUnits.Contains(acquisitionUnit.Id) || !allowedUnits.Contains(saleUnit.Id)))
                    throw new ArticleImportValidationException(
                        "unit_not_allowed_for_category",
                        $"La categoría «{categoryPlansByRow[row.RowNumber].Path}» no permite la unidad de adquisición o de stock indicada en la fila {row.RowNumber}.");

                var brandReference = FindReference(previewRow, "brand", row.BrandName);
                if (IsExisting(brandReference))
                {
                    if (!brandsById.TryGetValue(brandReference.ResolvedId!.Value, out var brand) ||
                        brand.CategoryId != category.Id)
                        throw new ArticleImportValidationException(
                            "brand_no_longer_available",
                            $"La marca de la fila {row.RowNumber} ya no pertenece a la categoría seleccionada.");
                }
                else if (IsApprovedNew(brandReference))
                {
                    if (category.InventoryId != masterInventoryId || masterInventoryId <= 0)
                        throw new ArticleImportValidationException(
                            "brand_requires_master_category",
                            $"La marca nueva de la fila {row.RowNumber} solo puede registrarse en una categoría del catálogo maestro.");

                    if (string.IsNullOrWhiteSpace(row.BrandName) || row.BrandName.Trim().Length > 255)
                        throw new ArticleImportValidationException(
                            "invalid_brand_name", $"El nombre de marca de la fila {row.RowNumber} no es válido.");
                }
                else
                {
                    throw UnresolvedReference("brand", row.BrandName, row.RowNumber);
                }

                if (row.SupplierRuc is not null)
                {
                    var supplierReference = FindReference(previewRow, "supplier", row.SupplierRuc);
                    if (!IsExisting(supplierReference) ||
                        !suppliersById.ContainsKey(supplierReference.ResolvedId!.Value))
                        throw new ArticleImportValidationException(
                            "supplier_no_longer_available",
                            $"El proveedor con RUC {row.SupplierRuc} ya no está activo o no pertenece a esta empresa.");
                }

                ValidateParameterReference(
                    previewRow, "status", row.StatusName, companyId, masterInventoryId,
                    parametersById, parameterByKey, plannedParameters);
                ValidateParameterReference(
                    previewRow, "condition", row.ConditionName, companyId, masterInventoryId,
                    parametersById, parameterByKey, plannedParameters);
                ValidateParameterReference(
                    previewRow, "location", row.LocationName, companyId, masterInventoryId,
                    parametersById, parameterByKey, plannedParameters);

                var categoryPlan = categoryPlansByRow[row.RowNumber];
                var tracking = ParseTrackingMode(category.TrackingMode);
                var series = data.Series.Where(item =>
                    CatalogNames.Key(item.ArticleCode) == CatalogNames.Key(row.Code)).ToList();

                if (categoryPlan.CreatedFromScratch)
                {
                    var invalidStock = row.Stock is null || row.Stock < 0 ||
                        (tracking == TrackingMode.Standard &&
                            (row.StockHasDecimalSeparator || decimal.Truncate(row.Stock.Value) != row.Stock.Value || series.Count > 0)) ||
                        (tracking == TrackingMode.Bulk &&
                            (!row.StockHasDecimalSeparator || series.Count > 0)) ||
                        (tracking == TrackingMode.Serialized && row.StockHasDecimalSeparator);

                    if (invalidStock)
                        throw new ArticleImportValidationException(
                            "category_tracking_conflict",
                            $"El stock o las series del artículo «{row.Code}» ya no coinciden con el seguimiento inferido de su categoría. Actualiza la vista previa.");
                }

                if (tracking == TrackingMode.Serialized)
                {
                    if (row.Stock is null || row.Stock < 1 || row.Stock > 1000 ||
                        decimal.Truncate(row.Stock.Value) != row.Stock.Value ||
                        series.Count != row.Stock.Value)
                        throw new ArticleImportValidationException(
                            "serialized_stock_mismatch",
                            $"El artículo «{row.Code}» necesita una serie válida por cada unidad de stock inicial.");

                    ValidateSerializedDetails(category, series, row.RowNumber);
                    foreach (var unit in series)
                        ValidateParameterReference(
                            previewRow, "series.status", unit.StatusName, companyId, masterInventoryId,
                            parametersById, parameterByKey, plannedParameters);
                }
                else if (series.Count > 0)
                {
                    throw new ArticleImportValidationException(
                        "series_not_allowed",
                        $"La fila SERIES contiene unidades para el artículo «{row.Code}», cuya categoría no es serializada.");
                }
            }

            // All checks that can fail due to business data are complete. Create catalog
            // references first so their generated IDs can be assigned to the new articles.
            var newCategoryPlans = categoryPlansByRow.Values
                .Where(plan => plan.IsNew)
                .DistinctBy(plan => CatalogNames.Key(plan.Path))
                .ToList();

            var newRootPlans = newCategoryPlans
                .Select(plan => plan.RootCategory)
                .Where(root => root is { Id: 0 })
                .Cast<Category>()
                .DistinctBy(root => CatalogNames.Key(root.Name))
                .ToList();

            if (newRootPlans.Count > 0)
            {
                db.Categories.AddRange(newRootPlans);
                await db.SaveChangesAsync(cancellationToken);
            }

            foreach (var plan in newCategoryPlans)
            {
                if (plan.RootCategory is null)
                    throw new ArticleImportValidationException(
                        "category_root_missing",
                        $"No se pudo determinar la categoría raíz de «{plan.Path}».");

                plan.Category.ParentCategoryId = plan.RootCategory.Id;
                db.Categories.Add(plan.Category);
            }

            if (newCategoryPlans.Count > 0)
                await db.SaveChangesAsync(cancellationToken);

            var createdCategoriesCount = newCategoryPlans.Count + newRootPlans.Count;

            var categoryUnitLinks = newCategoryPlans.SelectMany(plan =>
                plan.UnitIds.Select(unitId => new CategoryMeasurementUnit
                {
                    CategoryId = plan.Category.Id,
                    MeasurementUnitId = unitId,
                    CompanyId = companyId
                })).ToList();

            if (categoryUnitLinks.Count > 0)
                db.CategoryMeasurementUnits.AddRange(categoryUnitLinks);

            var plannedBrands = new Dictionary<string, Brand>(StringComparer.Ordinal);
            foreach (var row in data.Articles)
            {
                var previewRow = FindPreviewRow(snapshot, row.RowNumber);
                var category = categoryPlansByRow[row.RowNumber].Category;
                var brandReference = FindReference(previewRow, "brand", row.BrandName);
                if (!IsApprovedNew(brandReference))
                    continue;

                var key = $"{category.Id}|{CatalogNames.Key(row.BrandName)}";
                var exact = brands.FirstOrDefault(item =>
                    item.CategoryId == category.Id &&
                    CatalogNames.Key(item.Name) == CatalogNames.Key(row.BrandName));

                if (exact is not null)
                {
                    plannedBrands[key] = exact;
                    continue;
                }

                if (!plannedBrands.ContainsKey(key))
                {
                    plannedBrands[key] = new Brand
                    {
                        InventoryId = masterInventoryId,
                        CategoryId = category.Id,
                        CompanyId = companyId,
                        Name = row.BrandName!.Trim(),
                        NameKey = CatalogNames.Key(row.BrandName),
                        IsActive = true
                    };
                }
            }

            foreach (var brand in plannedBrands.Values.Where(item => item.Id == 0))
                db.Brands.Add(brand);

            foreach (var parameter in plannedParameters.Values.Where(item => item.Id == 0))
                db.Parameters.Add(parameter);

            var createdBrandsCount = plannedBrands.Values.Count(item => !brandsById.ContainsKey(item.Id));
            var createdParametersCount = plannedParameters.Values.Count(item => !parametersById.ContainsKey(item.Id));

            if (categoryUnitLinks.Count > 0 ||
                plannedBrands.Values.Any(item => item.Id == 0) ||
                plannedParameters.Values.Any(item => item.Id == 0))
                await db.SaveChangesAsync(cancellationToken);

            var importedArticles = new List<Article>(data.Articles.Count);
            var openingStocks = new Dictionary<Article, decimal>();
            foreach (var row in data.Articles)
            {
                var previewRow = FindPreviewRow(snapshot, row.RowNumber);
                var category = categoryPlansByRow[row.RowNumber].Category;
                var brandReference = FindReference(previewRow, "brand", row.BrandName);
                var brandId = ResolveBrandId(
                    brandReference, category, row.BrandName, row.RowNumber, brands, plannedBrands);
                var supplierId = row.SupplierRuc is null
                    ? null
                    : FindReference(previewRow, "supplier", row.SupplierRuc).ResolvedId;

                var statusId = ResolveParameterId(
                    previewRow, "status", row.StatusName, parametersById, plannedParameters);
                var conditionId = ResolveParameterId(
                    previewRow, "condition", row.ConditionName, parametersById, plannedParameters);
                var locationId = ResolveParameterId(
                    previewRow, "location", row.LocationName, parametersById, plannedParameters);

                var acquisitionUnit = ResolveUnit(previewRow, "acquisitionUnit", row.AcquisitionUnit, unitsById);
                var saleUnit = ResolveUnit(previewRow, "saleUnit", row.SaleUnit, unitsById);

                var tracking = ParseTrackingMode(category.TrackingMode);
                var series = data.Series.Where(item =>
                    CatalogNames.Key(item.ArticleCode) == CatalogNames.Key(row.Code)).ToList();

                var article = new Article
                {
                    InventoryId = batch.InventoryId,
                    CompanyId = companyId,
                    CategoryId = category.Id,
                    BrandId = brandId,
                    Code = row.Code!.Trim(),
                    Barcode = row.Barcode?.Trim(),
                    Name = row.Name!.Trim(),
                    Model = row.Model!.Trim(),
                    Tracking = tracking,
                    Presentation = row.Presentation,
                    Stock = row.Stock!.Value,
                    MeasurementUnit = saleUnit.UnitName,
                    AcquisitionUnit = acquisitionUnit.UnitName,
                    SaleUnit = saleUnit.UnitName,
                    ConversionFactor = row.ConversionFactor,
                    AcquisitionPrice = row.AcquisitionPrice,
                    AcquisitionCurrency = row.AcquisitionCurrency,
                    SalePrice = row.SalePrice,
                    SaleCurrency = row.SaleCurrency,
                    SupplierId = supplierId,
                    StatusId = statusId,
                    ConditionId = conditionId,
                    LocationId = locationId,
                    FixedAsset = row.FixedAsset,
                    UsefulLifeMonths = row.UsefulLifeMonths,
                    WarrantyEndDate = ToUtc(row.WarrantyEndDate),
                    AcquisitionDate = ToUtc(row.AcquisitionDate),
                    ActionId = 1,
                    Characteristics = SerializeAttributes(row.Attributes),
                    Observation = row.Observation,
                    RegistrationDate = now,
                    IsActive = true,
                    Details = tracking == TrackingMode.Serialized
                        ? series.Select(unit => new ArticleDetails
                        {
                            // Imported serialized units enter the same default warehouse
                            // that receives the article's opening stock movement.
                            WarehouseId = defaultWarehouseId.Value,
                            SerialNumber = unit.SerialNumber!.Trim(),
                            Attr1 = unit.Attributes.ElementAtOrDefault(0),
                            Attr2 = unit.Attributes.ElementAtOrDefault(1),
                            Attr3 = unit.Attributes.ElementAtOrDefault(2),
                            Attr4 = unit.Attributes.ElementAtOrDefault(3),
                            Attr5 = unit.Attributes.ElementAtOrDefault(4),
                            Attr6 = unit.Attributes.ElementAtOrDefault(5),
                            StatusId = string.IsNullOrWhiteSpace(unit.StatusName)
                                ? statusId
                                : ResolveParameterId(
                                    previewRow, "series.status", unit.StatusName,
                                    parametersById, plannedParameters),
                            IsActive = true,
                            RegistrationDate = now
                        }).ToList()
                        : []
                };

                openingStocks.Add(article, article.Stock);
                article.Stock = 0m;
                importedArticles.Add(article);
                db.Articles.Add(article);
            }

            await db.SaveChangesAsync(cancellationToken);

            var committedArticles = new List<ArticleImportCommittedArticle>(importedArticles.Count);
            foreach (var article in importedArticles)
            {
                var stockResult = await WarehouseSaleStockWriter.ApplyDeltaAsync(
                    db, article, openingStocks[article], defaultWarehouseId.Value, cancellationToken);
                if (!stockResult.Success)
                    throw new ArticleImportValidationException(
                        "opening_stock_failed",
                        stockResult.Error ?? $"No se pudo registrar el stock inicial de «{article.Name}».");

                committedArticles.Add(new ArticleImportCommittedArticle(
                    article.Id, article.Code, article.Name));

                db.Movements.Add(new Movement
                {
                    ArticleId = article.Id,
                    EmployeeId = employeeId,
                    CompanyId = companyId,
                    WarehouseId = defaultWarehouseId.Value,
                    ActionId = 1,
                    MovementDate = now,
                    Observation = "Registro inicial del producto en almacén",
                    Amount = openingStocks[article],
                    SalePrice = article.SalePrice ?? 0m
                });

                db.HistoryLogs.Add(new HistoryLog
                {
                    LogDate = now,
                    Username = username,
                    ModuleName = "Inventario",
                    ActionName = "Creación",
                    Detail = $"Producto «{article.Name}» agregado por «{username}» el «{now.ToLocalTime():dd/MM/yyyy HH:mm}».",
                    CompanyId = companyId
                });
            }

            await db.SaveChangesAsync(cancellationToken);

            var result = new ArticleImportCommitResult(
                batch.Id,
                now,
                importedArticles.Count,
                importedArticles.Sum(article => article.Details.Count),
                createdCategoriesCount,
                createdBrandsCount,
                createdParametersCount,
                committedArticles,
                WasAlreadyCommitted: false);

            batch.Status = ImportBatchStatuses.Committed;
            batch.CommittedAtUtc = now;
            batch.CommitResultJson = JsonSerializer.Serialize(result, JsonOptions);
            await db.SaveChangesAsync(cancellationToken);

            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);

            return result;
        }
        catch (DbUpdateException ex)
        {
            if (transaction is not null)
                await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();

            var detail = ex.InnerException?.Message ?? ex.Message;
            Console.WriteLine($"[IMPORT COMMIT DB ERROR] {detail}");

            throw new ArticleImportValidationException(
                "commit_conflict",
                "No se pudo confirmar el lote porque alguna referencia cambió o existe un registro duplicado. Actualiza la vista previa y vuelve a intentarlo.");
        }
        catch
        {
            if (transaction is not null)
                await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<ImportBatch?> LoadBatchForUpdateAsync( Guid batchId, int companyId, int userId, CancellationToken cancellationToken)
    {
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
        {
            return await db.ImportBatches
                .FromSqlInterpolated($"""
                    SELECT * FROM "ImportBatches"
                    WHERE "Id" = {batchId}
                      AND "CompanyId" = {companyId}
                      AND "UserId" = {userId}
                      AND "Module" = {ArticleExcelSchema.Module}
                    FOR UPDATE
                    """)
                .SingleOrDefaultAsync(cancellationToken);
        }

        return await db.ImportBatches.FirstOrDefaultAsync(batch =>
            batch.Id == batchId &&
            batch.CompanyId == companyId &&
            batch.UserId == userId &&
            batch.Module == ArticleExcelSchema.Module,
            cancellationToken);
    }

    private async Task<bool> CanWriteInventoryAsync( int inventoryId, int companyId, int userId, bool isDeveloper, CancellationToken cancellationToken)
    {
        if (!await db.Inventories.AsNoTracking().AnyAsync(inventory =>
            inventory.Id == inventoryId &&
            inventory.CompanyId == companyId &&
            inventory.IsActive &&
            !inventory.IsMaster,
            cancellationToken))
            return false;

        return await inventoryScope.GetAccessibleInventoryIds(
                companyId, userId, isDeveloper, requireWrite: true)
            .AnyAsync(id => id == inventoryId, cancellationToken);
    }

    private static T Deserialize<T>(string json, string message)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions)
                ?? throw new JsonException("Empty JSON.");
        }
        catch (JsonException)
        {
            throw new ArticleImportValidationException("batch_data_invalid", message);
        }
    }

    private static ArticleImportCommitResult ReadCommittedResult(ImportBatch batch)
    {
        if (string.IsNullOrWhiteSpace(batch.CommitResultJson))
            throw new ArticleImportValidationException(
                "commit_result_missing",
                "El lote figura como confirmado, pero no contiene su resultado idempotente. Contacta con soporte antes de repetir la operación.");

        var result = Deserialize<ArticleImportCommitResult>(
            batch.CommitResultJson, "El resultado de confirmación guardado está dañado.");
        return result with { WasAlreadyCommitted = true };
    }

    private static void ValidateReadyBatch(ArticleImportWorkbookData data, ArticleImportBatchSnapshot snapshot)
    {
        if (data.Articles.Count == 0 || data.Articles.Count != snapshot.Rows.Count ||
            snapshot.Summary.TotalArticles != data.Articles.Count ||
            snapshot.Summary.TotalSeries != data.Series.Count)
            throw new ArticleImportValidationException(
                "batch_data_mismatch",
                "La cantidad de artículos del lote no coincide con su vista previa. Vuelve a cargar el archivo.");

        var blockingGlobal = snapshot.GlobalDiagnostics.FirstOrDefault(issue =>
            issue.Severity is "error" or "blocking");
        if (blockingGlobal is not null)
            throw new ArticleImportValidationException(
                "batch_not_ready",
                $"El lote tiene un problema general que impide confirmar: {blockingGlobal.Message}");

        var blockedRow = snapshot.Rows.FirstOrDefault(row => row.Status != "ready");
        if (blockedRow is not null)
            throw new ArticleImportValidationException(
                "batch_not_ready",
                $"La fila {blockedRow.RowNumber} todavía requiere revisión o contiene errores. Resuelve todos los pendientes antes de confirmar.");

        foreach (var row in snapshot.Rows)
        {
            if (row.Issues.Any(issue => issue.Severity is "error" or "blocking"))
                throw new ArticleImportValidationException(
                    "batch_not_ready",
                    $"La fila {row.RowNumber} contiene validaciones pendientes.");
            foreach (var reference in row.References)
            {
                if (reference.Status is not ("existing" or "resolved_existing" or "approved_new"))
                    throw UnresolvedReference(reference.ReferenceType, reference.SubmittedValue, row.RowNumber);
                if ((reference.Status is "existing" or "resolved_existing") && !reference.ResolvedId.HasValue)
                    throw UnresolvedReference(reference.ReferenceType, reference.SubmittedValue, row.RowNumber);
                if (reference.Status == "approved_new" &&
                    reference.ReferenceType == "category")
                {
                    var hasTemplate = reference.TemplateId is > 0;
                    var canCreateFromScratch = reference.CategoryCreationMode == "scratch" &&
                        IsSupportedTrackingMode(reference.TrackingMode);
                    if (!hasTemplate && !canCreateFromScratch)
                        throw new ArticleImportValidationException(
                            "category_configuration_required",
                            $"La categoría nueva de la fila {row.RowNumber} no tiene una plantilla válida ni una configuración inferida.");
                }
            }
        }
    }

    private async Task<Dictionary<int, CategoryPlan>> BuildCategoryPlansAsync(
        ArticleImportWorkbookData data,
        ArticleImportBatchSnapshot snapshot,
        int inventoryId,
        int companyId,
        int masterInventoryId,
        DateTime now,
        string username,
        CancellationToken cancellationToken)
    {
        var byPath = new Dictionary<string, CategoryPlan>(StringComparer.Ordinal);
        var byRow = new Dictionary<int, CategoryPlan>();
        var rootsByKey = new Dictionary<string, Category>(StringComparer.Ordinal);

        var companyCategories = await db.Categories.AsNoTracking()
            .Where(item => item.CompanyId == companyId && item.IsActive)
            .ToListAsync(cancellationToken);

        var categoriesById = companyCategories.ToDictionary(item => item.Id);
        foreach (var rootItem in companyCategories.Where(item =>
                     item.InventoryId == masterInventoryId && item.ParentCategoryId == null))
        {
            rootsByKey.TryAdd(CatalogNames.Key(rootItem.Name), rootItem);
        }

        var unitLinks = await db.CategoryMeasurementUnits.AsNoTracking()
            .Where(link => link.CompanyId == companyId)
            .ToListAsync(cancellationToken);

        var unitIdsByCategoryId = unitLinks
            .GroupBy(link => link.CategoryId)
            .ToDictionary(group => group.Key, group => group.Select(link => link.MeasurementUnitId).ToHashSet());

        foreach (var row in data.Articles)
        {
            var previewRow = FindPreviewRow(snapshot, row.RowNumber);
            var reference = FindReference(previewRow, "category", row.CategoryPath);

            if (IsExisting(reference))
            {
                var id = reference.ResolvedId!.Value;
                if (!categoriesById.TryGetValue(id, out var category) ||
                    !category.ParentCategoryId.HasValue ||
                    (category.InventoryId != inventoryId &&
                     (masterInventoryId <= 0 || category.InventoryId != masterInventoryId)))
                    throw new ArticleImportValidationException(
                        "category_no_longer_available",
                        $"La categoría de la fila {row.RowNumber} ya no está activa o no pertenece al inventario.");

                var allowed = unitIdsByCategoryId.GetValueOrDefault(category.Id) ?? [];
                byRow[row.RowNumber] = new CategoryPlan(category, false, category.Name, allowed.ToHashSet());
                continue;
            }

            if (!IsApprovedNew(reference))
                throw UnresolvedReference("category", row.CategoryPath, row.RowNumber);

            if (masterInventoryId <= 0)
                throw new ArticleImportValidationException(
                    "master_inventory_missing",
                    "No existe un inventario maestro activo para crear la categoría.");

            var submittedCategoryPath = reference.SubmittedValue ?? string.Empty;
            var segments = submittedCategoryPath
                .Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

            string rootName;
            string childName;
            if (segments.Length == 1)
            {
                rootName = "General";
                childName = segments[0];
            }
            else if (segments.Length == 2)
            {
                rootName = segments[0];
                childName = segments[1];
            }
            else
            {
                throw new ArticleImportValidationException(
                    "unsupported_category_depth",
                    $"La categoría «{reference.SubmittedValue}» debe tener un solo nombre o la ruta «Categoría raíz / Subcategoría». No se admiten más de dos niveles.");
            }

            if (rootName.Length == 0 || rootName.Length > 255 ||
                childName.Length == 0 || childName.Length > 255)
                throw new ArticleImportValidationException(
                    "invalid_category_name",
                    $"La ruta de categoría de la fila {row.RowNumber} contiene un nombre vacío o demasiado largo.");

            var pathKey = CatalogNames.Key(reference.SubmittedValue);
            var categoryCreationMode = reference.TemplateId.HasValue ? "template" : reference.CategoryCreationMode;
            var isScratch = categoryCreationMode == "scratch";
            var plannedTrackingMode = isScratch
                ? reference.TrackingMode
                : null;
            var plannedReturnable = isScratch && reference.IsReturnable == true;

            if (byPath.TryGetValue(pathKey, out var repeatedPlan))
            {
                if (repeatedPlan.TemplateId != reference.TemplateId ||
                    repeatedPlan.CategoryCreationMode != categoryCreationMode ||
                    repeatedPlan.Category.TrackingMode != (isScratch ? plannedTrackingMode : repeatedPlan.Category.TrackingMode) ||
                    (isScratch && repeatedPlan.Category.IsReturnable != plannedReturnable))
                    throw new ArticleImportValidationException(
                        "category_configuration_mismatch",
                        $"La categoría «{reference.SubmittedValue}» tiene configuraciones diferentes en distintas filas del mismo lote.");
                byRow[row.RowNumber] = repeatedPlan;
                continue;
            }

            var rootKey = CatalogNames.Key(rootName);
            if (!rootsByKey.TryGetValue(rootKey, out var root))
            {
                root = new Category
                {
                    InventoryId = masterInventoryId,
                    ParentCategoryId = null,
                    TrackingMode = null,
                    NamingMethod = null,
                    Name = rootName,
                    NameKey = rootKey,
                    IsReturnable = false,
                    CreationDate = now,
                    CreationUser = username,
                    IsActive = true,
                    CompanyId = companyId
                };
                rootsByKey[rootKey] = root;
            }

            var childKey = CatalogNames.Key(childName);
            var existingChild = root.Id > 0
                ? companyCategories.FirstOrDefault(item =>
                    item.InventoryId == masterInventoryId &&
                    item.ParentCategoryId == root.Id &&
                    item.NameKey == childKey)
                : null;

            if (existingChild is not null)
            {
                if (isScratch &&
                    (ParseTrackingMode(existingChild.TrackingMode) != ParseTrackingMode(reference.TrackingMode) ||
                     existingChild.IsReturnable != plannedReturnable ||
                     !string.Equals(existingChild.NamingMethod, "Nombre", StringComparison.Ordinal)))
                    throw new ArticleImportValidationException(
                        "category_created_since_preview",
                        $"La categoría «{reference.SubmittedValue}» se creó mientras revisabas el lote, pero su configuración es diferente. Actualiza la vista previa.");

                var existingUnits = unitIdsByCategoryId.GetValueOrDefault(existingChild.Id) ?? [];
                var existingPlan = new CategoryPlan(
                    existingChild, false, submittedCategoryPath, existingUnits.ToHashSet());
                byPath[pathKey] = existingPlan;
                byRow[row.RowNumber] = existingPlan;
                continue;
            }

            Category newCategory;
            HashSet<int> unitIds;
            int? templateId = null;

            if (!isScratch)
            {
                if (!reference.TemplateId.HasValue || reference.TemplateId.Value <= 0)
                    throw new ArticleImportValidationException(
                        "category_configuration_required",
                        $"La categoría «{reference.SubmittedValue}» no tiene una categoría modelo seleccionada.");

                var templatePool = reference.TemplateCandidates ?? reference.Candidates;
                if (templatePool?.All(candidate => candidate.Id != reference.TemplateId.Value) != false)
                    throw new ArticleImportValidationException(
                        "category_template_not_allowed",
                        $"La categoría modelo seleccionada para «{reference.SubmittedValue}» ya no forma parte de las opciones de este lote.");

                if (!categoriesById.TryGetValue(reference.TemplateId.Value, out var template) ||
                    template.InventoryId != masterInventoryId ||
                    !template.ParentCategoryId.HasValue)
                    throw new ArticleImportValidationException(
                        "category_template_not_available",
                        $"La categoría modelo de «{reference.SubmittedValue}» ya no está disponible en el catálogo maestro.");

                unitIds = (unitIdsByCategoryId.GetValueOrDefault(template.Id) ?? []).ToHashSet();
                templateId = template.Id;
                newCategory = new Category
                {
                    InventoryId = masterInventoryId,
                    ParentCategoryId = root.Id > 0 ? root.Id : null,
                    TrackingMode = template.TrackingMode,
                    NamingMethod = template.NamingMethod,
                    Name = childName,
                    Description = template.Description,
                    NameKey = childKey,
                    IsReturnable = template.IsReturnable,
                    CreationDate = now,
                    CreationUser = username,
                    IsActive = true,
                    CompanyId = companyId,
                    Label1 = template.Label1,
                    IsUnique1 = template.IsUnique1,
                    Label2 = template.Label2,
                    IsUnique2 = template.IsUnique2,
                    Label3 = template.Label3,
                    IsUnique3 = template.IsUnique3,
                    Label4 = template.Label4,
                    IsUnique4 = template.IsUnique4,
                    Label5 = template.Label5,
                    IsUnique5 = template.IsUnique5,
                    Label6 = template.Label6,
                    IsUnique6 = template.IsUnique6
                };
            }
            else
            {
                if (!IsSupportedTrackingMode(reference.TrackingMode))
                    throw new ArticleImportValidationException(
                        "category_tracking_not_inferable",
                        $"No se pudo deducir el seguimiento de «{reference.SubmittedValue}». Actualiza la vista previa.");

                unitIds = new HashSet<int>();
                foreach (var matchingRow in data.Articles.Where(item =>
                             CatalogNames.Key(item.CategoryPath) == pathKey))
                {
                    var matchingPreview = FindPreviewRow(snapshot, matchingRow.RowNumber);
                    var acquisition = FindReference(matchingPreview, "acquisitionUnit", matchingRow.AcquisitionUnit);
                    var sale = FindReference(matchingPreview, "saleUnit", matchingRow.SaleUnit);
                    if (!IsExisting(acquisition) || !IsExisting(sale))
                        throw new ArticleImportValidationException(
                            "category_units_unresolved",
                            $"Las unidades de «{reference.SubmittedValue}» deben existir en el catálogo global.");
                    unitIds.Add(acquisition.ResolvedId!.Value);
                    unitIds.Add(sale.ResolvedId!.Value);
                }

                newCategory = new Category
                {
                    InventoryId = masterInventoryId,
                    ParentCategoryId = root.Id > 0 ? root.Id : null,
                    TrackingMode = ((int)ParseTrackingMode(reference.TrackingMode)).ToString(),
                    NamingMethod = "Nombre",
                    Name = childName,
                    Description = null,
                    NameKey = childKey,
                    IsReturnable = reference.IsReturnable ?? false,
                    CreationDate = now,
                    CreationUser = username,
                    IsActive = true,
                    CompanyId = companyId,
                    Label1 = null,
                    IsUnique1 = false,
                    Label2 = null,
                    IsUnique2 = false,
                    Label3 = null,
                    IsUnique3 = false,
                    Label4 = null,
                    IsUnique4 = false,
                    Label5 = null,
                    IsUnique5 = false,
                    Label6 = null,
                    IsUnique6 = false
                };
            }

            var plan = new CategoryPlan(
                newCategory,
                true,
                submittedCategoryPath,
                unitIds,
                templateId,
                root,
                isScratch,
                categoryCreationMode);
            byPath[pathKey] = plan;
            byRow[row.RowNumber] = plan;
        }

        return byRow;
    }

    private static void ValidateParameterReference(
        ArticleImportPreviewRow row,
        string referenceType,
        string? submittedValue,
        int companyId,
        int masterInventoryId,
        IReadOnlyDictionary<int, Parameters> parametersById,
        IReadOnlyDictionary<string, Parameters> parameterByKey,
        IDictionary<string, Parameters> plannedParameters)
    {
        if (string.IsNullOrWhiteSpace(submittedValue))
            return;

        var reference = FindReference(row, referenceType, submittedValue);
        var expectedType = ParameterType(referenceType);

        if (IsExisting(reference))
        {
            if (!parametersById.TryGetValue(reference.ResolvedId!.Value, out var parameter) ||
                NormalizeParameterType(parameter.ParameterType) != NormalizeParameterType(expectedType))
                throw new ArticleImportValidationException(
                    "parameter_no_longer_available",
                    $"El parámetro «{submittedValue}» ({expectedType}) de la fila {row.RowNumber} ya no pertenece al catálogo de la empresa.");
            return;
        }

        if (!IsApprovedNew(reference))
            throw UnresolvedReference(referenceType, submittedValue, row.RowNumber);

        if (masterInventoryId <= 0)
            throw new ArticleImportValidationException(
                "master_inventory_missing",
                "No existe un inventario maestro activo para crear el parámetro.");

        if (IsSecretParameter(expectedType, submittedValue))
            throw new ArticleImportValidationException(
                "parameter_creation_not_allowed",
                "No se permite crear parámetros de credenciales desde una importación de artículos.");

        var key = ParameterKey(expectedType, submittedValue);
        if (parameterByKey.TryGetValue(key, out var existing))
        {
            plannedParameters[key] = existing;
            return;
        }

        if (!plannedParameters.ContainsKey(key))
        {
            plannedParameters[key] = new Parameters
            {
                InventoryId = masterInventoryId,
                CompanyId = companyId,
                ParameterType = expectedType,
                Name = submittedValue.Trim()
            };
        }
    }

    private static string ParameterType(string referenceType) => referenceType switch
    {
        "status" or "series.status" => "Estado",
        "condition" => "Condicion",
        "location" => "Ubicacion",
        _ => throw new ArticleImportValidationException(
            "unsupported_parameter_type", $"No se admite crear el parámetro del tipo {referenceType}.")
    };

    private static string ParameterKey(string type, string name) =>
        $"{NormalizeParameterType(type)}|{CatalogNames.Key(name)}";

    private static string NormalizeParameterType(string? value) =>
        string.Concat(CatalogNames.Key(value).Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static bool IsSecretParameter(string type, string name)
    {
        var typeValue = type.ToUpperInvariant();
        var nameValue = name.ToUpperInvariant();
        return new[] { "API_KEY", "TOKEN", "PASSWORD", "SMTP", "SECRET", "CREDENTIAL", "AUTH_KEY" }
            .Any(part => typeValue.Contains(part, StringComparison.Ordinal) ||
                         nameValue.Contains(part, StringComparison.Ordinal));
    }

    private static void ValidateSerializedDetails(
        Category category,
        IReadOnlyCollection<ArticleImportSeriesData> series,
        int rowNumber)
    {
        var serials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var unit in series)
        {
            var serial = (unit.SerialNumber ?? string.Empty).Trim();
            if (serial.Length == 0 || serial.Length > 150 || !serials.Add(serial))
                throw new ArticleImportValidationException(
                    "invalid_serial_number",
                    $"La fila {rowNumber} contiene números de serie vacíos, repetidos o de más de 150 caracteres.");
        }

        var rules = new (string? Label, bool IsUnique, Func<ArticleImportSeriesData, string?> Read)[]
        {
            (category.Label1, category.IsUnique1, unit => unit.Attributes.ElementAtOrDefault(0)),
            (category.Label2, category.IsUnique2, unit => unit.Attributes.ElementAtOrDefault(1)),
            (category.Label3, category.IsUnique3, unit => unit.Attributes.ElementAtOrDefault(2)),
            (category.Label4, category.IsUnique4, unit => unit.Attributes.ElementAtOrDefault(3)),
            (category.Label5, category.IsUnique5, unit => unit.Attributes.ElementAtOrDefault(4)),
            (category.Label6, category.IsUnique6, unit => unit.Attributes.ElementAtOrDefault(5))
        };

        foreach (var rule in rules)
        {
            if (!rule.IsUnique || string.IsNullOrWhiteSpace(rule.Label))
                continue;

            var values = series.Select(rule.Read).Select(value => value?.Trim() ?? string.Empty).ToList();
            if (values.Any(string.IsNullOrWhiteSpace))
                throw new ArticleImportValidationException(
                    "required_unique_attribute",
                    $"Todas las series de la fila {rowNumber} deben completar el atributo único «{rule.Label}».");
            if (values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Count)
                throw new ArticleImportValidationException(
                    "duplicate_unique_attribute",
                    $"El atributo «{rule.Label}» debe ser diferente en cada serie de la fila {rowNumber}.");
        }
    }

    private static MeasurementUnit ResolveUnit(
        ArticleImportPreviewRow row,
        string referenceType,
        string? submittedValue,
        IReadOnlyDictionary<int, MeasurementUnit> unitsById)
    {
        if (string.IsNullOrWhiteSpace(submittedValue))
            throw UnresolvedReference(referenceType, submittedValue, row.RowNumber);

        var reference = FindReference(row, referenceType, submittedValue);
        if (!IsExisting(reference) ||
            !unitsById.TryGetValue(reference.ResolvedId!.Value, out var unit) ||
            CatalogNames.Key(unit.UnitName) != CatalogNames.Key(submittedValue))
            throw new ArticleImportValidationException(
                "measurement_unit_no_longer_available",
                $"La unidad «{submittedValue}» de la fila {row.RowNumber} ya no está disponible en el catálogo global.");

        return unit;
    }

    private static int? ResolveParameterId(
        ArticleImportPreviewRow row,
        string referenceType,
        string? submittedValue,
        IReadOnlyDictionary<int, Parameters> parametersById,
        IReadOnlyDictionary<string, Parameters> createdParametersByKey)
    {
        if (string.IsNullOrWhiteSpace(submittedValue))
            return null;

        var reference = FindReference(row, referenceType, submittedValue);
        if (IsExisting(reference))
            return parametersById[reference.ResolvedId!.Value].Id;

        var type = ParameterType(referenceType);
        var key = ParameterKey(type, submittedValue);
        if (createdParametersByKey.TryGetValue(key, out var created))
            return created.Id;

        throw UnresolvedReference(referenceType, submittedValue, row.RowNumber);
    }

    private static int ResolveBrandId(
        ArticleImportReferencePreview reference,
        Category category,
        string? submittedValue,
        int rowNumber,
        IReadOnlyCollection<Brand> existingBrands,
        IReadOnlyDictionary<string, Brand> createdBrands)
    {
        if (IsExisting(reference))
            return reference.ResolvedId!.Value;

        var key = $"{category.Id}|{CatalogNames.Key(submittedValue)}";
        var exact = existingBrands.FirstOrDefault(item =>
            item.CategoryId == category.Id &&
            CatalogNames.Key(item.Name) == CatalogNames.Key(submittedValue));
        if (exact is not null)
            return exact.Id;
        if (createdBrands.TryGetValue(key, out var created))
            return created.Id;

        throw UnresolvedReference("brand", submittedValue, rowNumber);
    }

    private static ArticleImportPreviewRow FindPreviewRow(
        ArticleImportBatchSnapshot snapshot,
        int rowNumber) =>
        snapshot.Rows.FirstOrDefault(row => row.RowNumber == rowNumber)
        ?? throw new ArticleImportValidationException(
            "preview_row_missing", $"No existe la fila {rowNumber} en la vista previa.");

    private static ArticleImportReferencePreview FindReference(
        ArticleImportPreviewRow row,
        string referenceType,
        string? submittedValue)
    {
        if (string.IsNullOrWhiteSpace(submittedValue))
            throw UnresolvedReference(referenceType, submittedValue, row.RowNumber);

        return row.References.FirstOrDefault(reference =>
                   reference.ReferenceType == referenceType &&
                   CatalogNames.Key(reference.SubmittedValue) == CatalogNames.Key(submittedValue))
               ?? throw UnresolvedReference(referenceType, submittedValue, row.RowNumber);
    }

    private static bool IsExisting(ArticleImportReferencePreview reference) =>
        (reference.Status is "existing" or "resolved_existing") && reference.ResolvedId.HasValue;

    private static bool IsApprovedNew(ArticleImportReferencePreview reference) =>
        reference.Status == "approved_new";

    private static ArticleImportValidationException UnresolvedReference(
        string referenceType,
        string? value,
        int rowNumber) =>
        new(
            "reference_not_resolved",
            $"La referencia «{value}» del campo {referenceType} en la fila {rowNumber} no está resuelta.");

    private static bool IsSupportedTrackingMode(string? value)
    {
        var key = CatalogNames.Key(value).Replace(" ", string.Empty, StringComparison.Ordinal);
        return key is "0" or "standard" or "estandar" or
            "1" or "serialized" or "serializado" or
            "2" or "bulk" or "agranel";
    }

    private static TrackingMode ParseTrackingMode(string? value)
    {
        var key = CatalogNames.Key(value).Replace(" ", string.Empty, StringComparison.Ordinal);
        return key switch
        {
            "1" or "serialized" or "serializado" => TrackingMode.Serialized,
            "2" or "bulk" or "agranel" => TrackingMode.Bulk,
            _ => TrackingMode.Standard
        };
    }

    private static string? SerializeAttributes(IReadOnlyList<string?> attributes)
    {
        if (attributes.All(string.IsNullOrWhiteSpace))
            return null;

        return JsonSerializer.Serialize(new
        {
            attr1 = attributes.ElementAtOrDefault(0),
            attr2 = attributes.ElementAtOrDefault(1),
            attr3 = attributes.ElementAtOrDefault(2),
            attr4 = attributes.ElementAtOrDefault(3),
            attr5 = attributes.ElementAtOrDefault(4),
            attr6 = attributes.ElementAtOrDefault(5)
        }, JsonOptions);
    }

    private async Task<string> ResolveUsernameAsync(
        int userId,
        int companyId,
        bool isDeveloper,
        CancellationToken cancellationToken)
    {
        var username = await db.Users.AsNoTracking()
            .Where(user => user.Id == userId &&
                (isDeveloper || user.CompanyId == companyId))
            .Select(user => user.Username)
            .FirstOrDefaultAsync(cancellationToken);

        return string.IsNullOrWhiteSpace(username) ? "Usuario Desconocido" : username.Trim();
    }

    private static DateTime? ToUtc(DateTime? value) =>
    value.HasValue
        ? value.Value.Kind switch
        {
            DateTimeKind.Utc => value.Value,
            DateTimeKind.Local => value.Value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)
        }
        : null;

    private sealed class CategoryPlan(
        Category category,
        bool isNew,
        string path,
        HashSet<int> unitIds,
        int? templateId = null,
        Category? rootCategory = null,
        bool createdFromScratch = false,
        string? categoryCreationMode = null)
    {
        public Category Category { get; set; } = category;
        public bool IsNew { get; } = isNew;
        public string Path { get; } = path;
        public HashSet<int> UnitIds { get; } = unitIds;
        public int? TemplateId { get; } = templateId;
        public Category? RootCategory { get; } = rootCategory;
        public bool CreatedFromScratch { get; } = createdFromScratch;
        public string? CategoryCreationMode { get; } = categoryCreationMode;
    }
}
