using ClosedXML.Excel;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Services;
using InventoryAPI.Services.ImportExport;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class ArticleImportBatchServiceTests
{
    [Fact]
    public async Task UploadAndAnalyzeAsync_StagesWorkbookAndResolvesLiveReferences()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var service = CreateService(db);
        var workbook = CreateWorkbook();

        var preview = await UploadAsync(service, workbook);

        Assert.NotNull(preview);
        Assert.Equal("pending_review", preview.Status);
        Assert.Equal(1, preview.Summary.TotalArticles);
        Assert.Equal(2, preview.Summary.TotalSeries);
        Assert.Equal(1, preview.Summary.ReadyRows);
        Assert.Equal(0, preview.Summary.InvalidRows);
        Assert.Equal(0, preview.Summary.BlockedRows);

        var row = Assert.Single(preview.Articles);
        Assert.Equal("ART-001", row.Code);
        Assert.Equal("ready", row.Status);
        Assert.Contains(row.References, item => item.ReferenceType == "category" && item.Status == "existing");
        Assert.Contains(row.References, item => item.ReferenceType == "brand" && item.Status == "existing");
        Assert.Contains(row.References, item => item.ReferenceType == "supplier" && item.Status == "existing");

        var batch = await db.ImportBatches.SingleAsync();
        Assert.Equal(5, batch.CompanyId);
        Assert.Equal(10, batch.InventoryId);
        Assert.Equal(7, batch.UserId);
        Assert.Equal(64, batch.FileHashSha256.Length);
        Assert.True(batch.ExpiresAtUtc > batch.CreatedAtUtc);
        Assert.Contains("\"articles\"", batch.NormalizedDataJson);
        Assert.Contains("\"serialNumber\":\"000012345678\"", batch.NormalizedDataJson);

        // Staging must not create articles, movements, or details in the operational inventory.
        Assert.Empty(await db.Articles.ToListAsync());
        Assert.Empty(await db.Movements.ToListAsync());
        Assert.Empty(await db.Set<ArticleDetails>().ToListAsync());
    }

    [Fact]
    public async Task UploadAndAnalyzeAsync_ReusesSameUnexpiredFileForSameUserAndInventory()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var service = CreateService(db);
        var workbook = CreateWorkbook();

        var first = await UploadAsync(service, workbook);
        var second = await UploadAsync(service, workbook);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first.BatchId, second.BatchId);
        Assert.True(second.ReusedExistingBatch);
        Assert.Single(await db.ImportBatches.ToListAsync());
    }

    [Fact]
    public async Task GetPreviewAsync_ReturnsOnlyTheOwningUserBatchAndRequiresWriteAccess()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var service = CreateService(db);
        var created = await UploadAsync(service, CreateWorkbook());

        Assert.NotNull(created);

        var own = await service.GetPreviewAsync(
            created.BatchId, companyId: 5, userId: 7, isDeveloper: false);
        var foreignUser = await service.GetPreviewAsync(
            created.BatchId, companyId: 5, userId: 8, isDeveloper: false);
        var foreignCompany = await service.GetPreviewAsync(
            created.BatchId, companyId: 99, userId: 7, isDeveloper: false);

        Assert.NotNull(own);
        Assert.Equal(created.BatchId, own.BatchId);
        Assert.Null(foreignUser);
        Assert.Null(foreignCompany);
    }

    [Fact]
    public async Task UploadAndAnalyzeAsync_BlocksUnregisteredSupplierAndUnresolvedCategory()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var service = CreateService(db);
        var workbook = CreateWorkbook(supplierRuc: "20999999999", categoryPath: "Tecnología / Pantallas");

        var preview = await UploadAsync(service, workbook, canManageMasterCatalog: true);

        Assert.NotNull(preview);
        var row = Assert.Single(preview.Articles);
        Assert.Equal("blocked", row.Status);
        Assert.Contains(row.Issues, issue => issue.Code == "supplier_not_registered");
        Assert.Contains(row.Issues, issue => issue.Code == "category_template_required");
        Assert.Contains(row.References, reference =>
            reference.ReferenceType == "category" && reference.Status == "requires_configuration");
    }

    [Fact]
    public async Task UploadAndAnalyzeAsync_RejectsChangedWorkbookHeaders()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var service = CreateService(db);
        var workbook = CreateWorkbook(changeHeader: true);

        var exception = await Assert.ThrowsAsync<ArticleImportValidationException>(() =>
            UploadAsync(service, workbook));

        Assert.Equal("header_mismatch", exception.Code);
        Assert.Empty(await db.ImportBatches.ToListAsync());
    }

    [Fact]
    public async Task UploadAndAnalyzeAsync_DoesNotAcceptFilesForInventoriesWithoutWriteAccess()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var service = CreateService(db);

        var result = await service.UploadAndAnalyzeAsync(
            new MemoryStream(CreateWorkbook()),
            "articulos.xlsx",
            inventoryId: 10,
            companyId: 5,
            userId: 8,
            isDeveloper: false,
            canManageMasterCatalog: false);

        Assert.Null(result);
        Assert.Empty(await db.ImportBatches.ToListAsync());
    }

    [Fact]
    public async Task CancelAsync_MarksStagedBatchCancelledWithoutDeletingItsAuditData()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var service = CreateService(db);
        var preview = await UploadAsync(service, CreateWorkbook());

        Assert.NotNull(preview);
        Assert.True(await service.CancelAsync(preview.BatchId, companyId: 5, userId: 7));
        Assert.False(await service.CancelAsync(preview.BatchId, companyId: 5, userId: 7));

        var stored = await db.ImportBatches.SingleAsync();
        Assert.Equal(ImportBatchStatuses.Cancelled, stored.Status);
        Assert.NotNull(stored.CancelledAtUtc);
        Assert.NotEqual("{}", stored.PreviewJson);
    }

    [Fact]
    public async Task SaveResolutionsAsync_PersistsCategoryTemplateChoiceAndReopensPreview()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var service = CreateService(db);
        var uploaded = await UploadAsync(
            service,
            CreateWorkbook(categoryPath: "Tecnología / Pantallas"),
            canManageMasterCatalog: true);

        Assert.NotNull(uploaded);
        var categoryReference = Assert.Single(
            Assert.Single(uploaded.Articles).References,
            reference => reference.ReferenceType == "category");
        Assert.Equal("requires_configuration", categoryReference.Status);
        Assert.Contains(categoryReference.Candidates!, candidate =>
            candidate.Id == 101 && candidate.DisplayValue == "Tecnología / Equipos");

        var saved = await service.SaveResolutionsAsync(
            uploaded.BatchId,
            companyId: 5,
            userId: 7,
            isDeveloper: false,
            canManageMasterCatalog: true,
            new SaveArticleImportResolutionsRequest(
            [
                new ArticleImportResolutionSelection(
                    RowNumber: 2,
                    ReferenceType: "category",
                    SubmittedValue: "Tecnología / Pantallas",
                    Action: "create_new",
                    TemplateId: 101)
            ]));

        Assert.NotNull(saved);
        var savedRow = Assert.Single(saved.Articles);
        var savedCategory = Assert.Single(
            savedRow.References,
            reference => reference.ReferenceType == "category");
        Assert.Equal("approved_new", savedCategory.Status);
        Assert.Equal(101, savedCategory.TemplateId);
        Assert.Equal("needs_review", savedRow.Status);

        var reopened = await service.GetPreviewAsync(
            uploaded.BatchId, companyId: 5, userId: 7, isDeveloper: false);
        Assert.NotNull(reopened);
        var reopenedCategory = Assert.Single(
            Assert.Single(reopened.Articles).References,
            reference => reference.ReferenceType == "category");
        Assert.Equal("approved_new", reopenedCategory.Status);
        Assert.Equal(101, reopenedCategory.TemplateId);

        var stored = await db.ImportBatches.SingleAsync();
        Assert.Contains("\"action\":\"create_new\"", stored.PreviewJson);
        Assert.Empty(await db.Articles.ToListAsync());
        Assert.Equal(2, await db.Categories.CountAsync());
    }

    [Fact]
    public async Task SaveResolutionsAsync_RejectsNewReferenceCreationWithoutMasterCatalogPermission()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var service = CreateService(db);
        var uploaded = await UploadAsync(
            service,
            CreateWorkbook(categoryPath: "Tecnología / Pantallas"),
            canManageMasterCatalog: false);

        Assert.NotNull(uploaded);
        var exception = await Assert.ThrowsAsync<ArticleImportValidationException>(() =>
            service.SaveResolutionsAsync(
                uploaded.BatchId,
                companyId: 5,
                userId: 7,
                isDeveloper: false,
                canManageMasterCatalog: false,
                new SaveArticleImportResolutionsRequest(
                [
                    new ArticleImportResolutionSelection(
                        RowNumber: 2,
                        ReferenceType: "category",
                        SubmittedValue: "Tecnología / Pantallas",
                        Action: "create_new",
                        TemplateId: 101)
                ])));

        Assert.Equal("manage_catalog_permission_required", exception.Code);
        var stored = await db.ImportBatches.SingleAsync();
        Assert.DoesNotContain("\"action\":\"create_new\"", stored.PreviewJson);
    }

    [Fact]
    public async Task SaveResolutionsAsync_RejectsCandidateIdsNotReturnedForThatReference()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        db.Categories.Add(new Category
        {
            Id = 102,
            InventoryId = 1,
            ParentCategoryId = 100,
            CompanyId = 5,
            Name = "Equipos",
            NameKey = "equipos",
            TrackingMode = "1",
            IsActive = true
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var uploaded = await UploadAsync(service, CreateWorkbook());
        Assert.NotNull(uploaded);

        var categoryReference = Assert.Single(
            Assert.Single(uploaded.Articles).References,
            reference => reference.ReferenceType == "category");
        Assert.Equal("ambiguous", categoryReference.Status);
        Assert.Contains(categoryReference.Candidates!, candidate => candidate.Id == 101);
        Assert.Contains(categoryReference.Candidates!, candidate => candidate.Id == 102);

        var exception = await Assert.ThrowsAsync<ArticleImportValidationException>(() =>
            service.SaveResolutionsAsync(
                uploaded.BatchId,
                companyId: 5,
                userId: 7,
                isDeveloper: false,
                canManageMasterCatalog: false,
                new SaveArticleImportResolutionsRequest(
                [
                    new ArticleImportResolutionSelection(
                        RowNumber: 2,
                        ReferenceType: "category",
                        SubmittedValue: "Tecnología / Equipos",
                        Action: "select_existing",
                        SelectedId: 999)
                ])));

        Assert.Equal("candidate_not_allowed", exception.Code);
    }

    [Fact]
    public async Task SaveResolutionsAsync_ResolvesWaitingBrandAfterCategorySelection()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var service = CreateService(db);
        var uploaded = await UploadAsync(
            service,
            CreateWorkbook(categoryPath: "Tecnología / Pantallas"),
            canManageMasterCatalog: false);

        Assert.NotNull(uploaded);
        var initialRow = Assert.Single(uploaded.Articles);
        var waitingBrand = Assert.Single(
            initialRow.References,
            reference => reference.ReferenceType == "brand");
        Assert.Equal("waiting_for_category", waitingBrand.Status);
        Assert.Empty(waitingBrand.Candidates ?? []);

        var saved = await service.SaveResolutionsAsync(
            uploaded.BatchId,
            companyId: 5,
            userId: 7,
            isDeveloper: false,
            canManageMasterCatalog: false,
            new SaveArticleImportResolutionsRequest(
            [
                new ArticleImportResolutionSelection(
                    RowNumber: 2,
                    ReferenceType: "category",
                    SubmittedValue: "Tecnología / Pantallas",
                    Action: "select_existing",
                    SelectedId: 101)
            ]));

        Assert.NotNull(saved);
        var updatedRow = Assert.Single(saved.Articles);
        var brand = Assert.Single(updatedRow.References, reference => reference.ReferenceType == "brand");
        Assert.Equal("resolved_existing", brand.Status);
        Assert.Equal(200, brand.ResolvedId);
        Assert.Equal("Acer", brand.MatchedValue);
        Assert.DoesNotContain(updatedRow.Issues, issue => issue.Code == "series_waiting_for_category");
        Assert.Equal("ready", updatedRow.Status);
    }

    [Fact]
    public async Task UploadAndAnalyzeAsync_DeduplicatesRepeatedSeriesParameterReferences()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var service = CreateService(db);
        var preview = await UploadAsync(service, CreateWorkbook());

        Assert.NotNull(preview);
        var row = Assert.Single(preview.Articles);
        Assert.Single(
            row.References,
            reference => reference.ReferenceType == "series.status" &&
                         reference.SubmittedValue == "Bueno");
    }

    [Fact]
    public async Task CommitAsync_CreatesSerializedArticlesAndOpeningHistory_AndIsIdempotent()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var preview = await UploadAsync(CreateService(db), CreateWorkbook());
        Assert.NotNull(preview);
        Assert.Equal("ready", Assert.Single(preview.Articles).Status);

        var commitService = CreateCommitService(db);
        var first = await commitService.CommitAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: false);

        Assert.NotNull(first);
        Assert.False(first.WasAlreadyCommitted);
        Assert.Equal(1, first.CreatedArticles);
        Assert.Equal(2, first.CreatedSeries);
        Assert.Equal(0, first.CreatedCategories);
        Assert.Equal(0, first.CreatedBrands);
        Assert.Equal(0, first.CreatedParameters);
        Assert.Equal("ART-001", Assert.Single(first.Articles).Code);

        var article = await db.Articles.SingleAsync();
        Assert.Equal(TrackingMode.Serialized, article.Tracking);
        Assert.Equal(2m, article.Stock);
        Assert.Equal(101, article.CategoryId);
        Assert.Equal(200, article.BrandId);
        var importedUnits = await db.Set<ArticleDetails>().ToListAsync();
        Assert.Equal(2, importedUnits.Count);
        Assert.All(importedUnits, unit =>
        {
            Assert.Equal(800, unit.WarehouseId);
            Assert.True(unit.IsActive);
        });
        Assert.Equal(1, await db.Movements.CountAsync());
        Assert.Equal(1, await db.HistoryLogs.CountAsync());

        var movement = await db.Movements.SingleAsync();
        Assert.Equal(article.Id, movement.ArticleId);
        Assert.Equal(2m, movement.Amount);
        Assert.Equal(1, movement.ActionId);
        Assert.Equal(800, movement.WarehouseId);

        var batch = await db.ImportBatches.SingleAsync();
        Assert.Equal(ImportBatchStatuses.Committed, batch.Status);
        Assert.NotNull(batch.CommittedAtUtc);
        Assert.False(string.IsNullOrWhiteSpace(batch.CommitResultJson));

        var replay = await commitService.CommitAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: false);

        Assert.NotNull(replay);
        Assert.True(replay.WasAlreadyCommitted);
        Assert.Equal(first.Articles, replay.Articles);
        Assert.Equal(1, await db.Articles.CountAsync());
        Assert.Equal(2, await db.Set<ArticleDetails>().CountAsync());
        Assert.Equal(1, await db.Movements.CountAsync());
        Assert.Equal(1, await db.HistoryLogs.CountAsync());
    }

    [Fact]
    public async Task CommitAsync_CreatesCategoryAndBrandFromTemplate_AndCopiesCategoryConfiguration()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var template = await db.Categories.SingleAsync(category => category.Id == 101);
        template.Label1 = "Capacidad";
        template.IsUnique1 = false;
        template.IsReturnable = false;
        template.NamingMethod = "Correlativo";
        await db.SaveChangesAsync();

        var batchService = CreateService(db);
        var preview = await UploadAsync(
            batchService,
            CreateWorkbook(categoryPath: "Tecnología / Pantallas"),
            canManageMasterCatalog: true);
        Assert.NotNull(preview);

        var categoryResolution = await batchService.SaveResolutionsAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: true,
            new SaveArticleImportResolutionsRequest(
            [
                new ArticleImportResolutionSelection(
                    RowNumber: 2,
                    ReferenceType: "category",
                    SubmittedValue: "Tecnología / Pantallas",
                    Action: "create_new",
                    TemplateId: 101)
            ]));
        Assert.NotNull(categoryResolution);

        var brandResolution = await batchService.SaveResolutionsAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: true,
            new SaveArticleImportResolutionsRequest(
            [
                new ArticleImportResolutionSelection(
                    RowNumber: 2,
                    ReferenceType: "brand",
                    SubmittedValue: "Acer",
                    Action: "create_new")
            ]));
        Assert.NotNull(brandResolution);
        Assert.Equal("ready", Assert.Single(brandResolution.Articles).Status);

        var committed = await CreateCommitService(db).CommitAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: true);

        Assert.NotNull(committed);
        Assert.Equal(1, committed.CreatedCategories);
        Assert.Equal(1, committed.CreatedBrands);
        Assert.Equal(1, committed.CreatedArticles);

        var category = await db.Categories.SingleAsync(item => item.Name == "Pantallas");
        Assert.Equal(1, category.InventoryId);
        Assert.Equal(100, category.ParentCategoryId);
        Assert.Equal("1", category.TrackingMode);
        Assert.Equal("Correlativo", category.NamingMethod);
        Assert.False(category.IsReturnable);
        Assert.Equal("Capacidad", category.Label1);
        Assert.False(category.IsUnique1);
        Assert.Contains(
            await db.CategoryMeasurementUnits.ToListAsync(),
            link => link.CategoryId == category.Id && link.MeasurementUnitId == 1);

        var brand = await db.Brands.SingleAsync(item => item.Name == "Acer" && item.CategoryId == category.Id);
        Assert.Equal(1, brand.InventoryId);
        var article = await db.Articles.SingleAsync();
        Assert.Equal(category.Id, article.CategoryId);
        Assert.Equal(brand.Id, article.BrandId);
        Assert.Equal(2, await db.Set<ArticleDetails>().CountAsync());
    }

    [Theory]
    [InlineData("Suministros", "General", "Suministros", "7", 0, TrackingMode.Standard)]
    [InlineData("Oficina / Materiales", "Oficina", "Materiales", "7", 0, TrackingMode.Standard)]
    [InlineData("Materiales a granel", "General", "Materiales a granel", "2.50", 0, TrackingMode.Bulk)]
    [InlineData("Materiales sin stock", "General", "Materiales sin stock", "0.00", 0, TrackingMode.Bulk)]
    [InlineData("Equipos serializados", "General", "Equipos serializados", "2", 2, TrackingMode.Serialized)]
    public async Task CommitAsync_CreatesRootAndChildFromScratch_AndInfersTracking(
        string categoryPath,
        string expectedRootName,
        string expectedChildName,
        string stockInput,
        int seriesCount,
        TrackingMode expectedTracking)
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var batchService = CreateService(db);
        var preview = await UploadAsync(
            batchService,
            CreateWorkbook(
                categoryPath: categoryPath,
                stockInput: stockInput,
                seriesCount: seriesCount),
            canManageMasterCatalog: true);

        Assert.NotNull(preview);
        var row = Assert.Single(preview.Articles);
        var categoryReference = Assert.Single(row.References, item => item.ReferenceType == "category");
        Assert.Equal(((int)expectedTracking).ToString(), categoryReference.TrackingMode);
        Assert.Contains(row.Issues, issue => issue.Code == "category_template_required");

        var categoryResolution = await batchService.SaveResolutionsAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: true,
            new SaveArticleImportResolutionsRequest(
            [
                new ArticleImportResolutionSelection(
                    RowNumber: 2,
                    ReferenceType: "category",
                    SubmittedValue: categoryPath,
                    Action: "create_new",
                    CategoryCreationMode: "scratch",
                    IsReturnable: true)
            ]));
        Assert.NotNull(categoryResolution);

        var brandResolution = await batchService.SaveResolutionsAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: true,
            new SaveArticleImportResolutionsRequest(
            [
                new ArticleImportResolutionSelection(
                    RowNumber: 2,
                    ReferenceType: "brand",
                    SubmittedValue: "Acer",
                    Action: "create_new")
            ]));
        Assert.NotNull(brandResolution);
        Assert.Equal("ready", Assert.Single(brandResolution.Articles).Status);

        var committed = await CreateCommitService(db).CommitAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: true);

        Assert.NotNull(committed);
        Assert.Equal(2, committed.CreatedCategories);
        Assert.Equal(1, committed.CreatedBrands);
        Assert.Equal(1, committed.CreatedArticles);

        var root = await db.Categories.SingleAsync(item =>
            item.Name == expectedRootName && item.ParentCategoryId == null);
        var category = await db.Categories.SingleAsync(item => item.Name == expectedChildName);
        Assert.Equal(root.Id, category.ParentCategoryId);
        Assert.Equal(1, category.InventoryId);
        Assert.Equal(((int)expectedTracking).ToString(), category.TrackingMode);
        Assert.Equal("Nombre", category.NamingMethod);
        Assert.True(category.IsReturnable);
        Assert.Contains(
            await db.CategoryMeasurementUnits.ToListAsync(),
            link => link.CategoryId == category.Id && link.MeasurementUnitId == 1);

        var article = await db.Articles.SingleAsync();
        Assert.Equal(category.Id, article.CategoryId);
        Assert.Equal(expectedTracking, article.Tracking);
        Assert.Equal(decimal.Parse(stockInput, System.Globalization.CultureInfo.InvariantCulture), article.Stock);
        Assert.Equal(seriesCount, await db.Set<ArticleDetails>().CountAsync());
    }

    [Fact]
    public async Task CommitAsync_CreatesApprovedParameterOnce_AndAssignsItToArticle()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var batchService = CreateService(db);
        var preview = await UploadAsync(
            batchService,
            CreateWorkbook(articleStatus: "En revisión"),
            canManageMasterCatalog: true);
        Assert.NotNull(preview);

        var saved = await batchService.SaveResolutionsAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: true,
            new SaveArticleImportResolutionsRequest(
            [
                new ArticleImportResolutionSelection(
                    RowNumber: 2,
                    ReferenceType: "status",
                    SubmittedValue: "En revisión",
                    Action: "create_new")
            ]));
        Assert.NotNull(saved);
        Assert.Equal("ready", Assert.Single(saved.Articles).Status);

        var result = await CreateCommitService(db).CommitAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: true);

        Assert.NotNull(result);
        Assert.Equal(1, result.CreatedParameters);
        var parameter = await db.Parameters.SingleAsync(item => item.Name == "En revisión");
        Assert.Equal("Estado", parameter.ParameterType);
        Assert.Equal(1, parameter.InventoryId);
        Assert.Equal(5, parameter.CompanyId);
        Assert.Equal(parameter.Id, (await db.Articles.SingleAsync()).StatusId);
    }

    [Fact]
    public async Task CommitAsync_RejectsBlockedBatchBeforeWritingAnyOperationalData()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        var preview = await UploadAsync(
            CreateService(db),
            CreateWorkbook(supplierRuc: "20999999999"));
        Assert.NotNull(preview);
        Assert.Equal("blocked", Assert.Single(preview.Articles).Status);

        var exception = await Assert.ThrowsAsync<ArticleImportValidationException>(() =>
            CreateCommitService(db).CommitAsync(
                preview.BatchId, companyId: 5, userId: 7,
                isDeveloper: false, canManageMasterCatalog: true));

        Assert.Equal("batch_not_ready", exception.Code);
        Assert.Empty(await db.Articles.ToListAsync());
        Assert.Empty(await db.Movements.ToListAsync());
        Assert.Empty(await db.HistoryLogs.ToListAsync());
        Assert.Equal(2, await db.Categories.CountAsync());
        Assert.Single(await db.Brands.ToListAsync());
        Assert.Equal(3, await db.Parameters.CountAsync());
        Assert.Equal(ImportBatchStatuses.PendingReview,
            (await db.ImportBatches.SingleAsync()).Status);
    }

    [Fact]
    public async Task CommitAsync_ValidatesTemplateUnitsBeforeCreatingAnyCatalogOrArticle()
    {
        await using var db = CreateDatabase();
        await SeedAsync(db);
        db.MeasurementUnits.Add(new MeasurementUnit
        {
            Id = 2,
            UnitName = "Caja",
            Abbreviation = "CJ"
        });
        db.CategoryMeasurementUnits.Add(new CategoryMeasurementUnit
        {
            Id = 2,
            CategoryId = 101,
            MeasurementUnitId = 2,
            CompanyId = 5
        });
        await db.SaveChangesAsync();

        var batchService = CreateService(db);
        var preview = await UploadAsync(
            batchService,
            CreateWorkbook(
                categoryPath: "Tecnología / Pantallas",
                acquisitionUnit: "Caja",
                saleUnit: "Caja"),
            canManageMasterCatalog: true);
        Assert.NotNull(preview);

        var savedCategory = await batchService.SaveResolutionsAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: true,
            new SaveArticleImportResolutionsRequest(
            [
                new ArticleImportResolutionSelection(
                    RowNumber: 2,
                    ReferenceType: "category",
                    SubmittedValue: "Tecnología / Pantallas",
                    Action: "create_new",
                    TemplateId: 101)
            ]));
        Assert.NotNull(savedCategory);

        var savedBrand = await batchService.SaveResolutionsAsync(
            preview.BatchId, companyId: 5, userId: 7,
            isDeveloper: false, canManageMasterCatalog: true,
            new SaveArticleImportResolutionsRequest(
            [
                new ArticleImportResolutionSelection(
                    RowNumber: 2,
                    ReferenceType: "brand",
                    SubmittedValue: "Acer",
                    Action: "create_new")
            ]));
        Assert.NotNull(savedBrand);
        Assert.Equal("ready", Assert.Single(savedBrand.Articles).Status);

        // The user reviewed a valid template/unit combination. If the template changes
        // before confirmation, commit must revalidate it and abort before any write.
        var removedTemplateUnit = await db.CategoryMeasurementUnits.SingleAsync(link =>
            link.CategoryId == 101 && link.MeasurementUnitId == 2);
        db.CategoryMeasurementUnits.Remove(removedTemplateUnit);
        await db.SaveChangesAsync();

        var exception = await Assert.ThrowsAsync<ArticleImportValidationException>(() =>
            CreateCommitService(db).CommitAsync(
                preview.BatchId, companyId: 5, userId: 7,
                isDeveloper: false, canManageMasterCatalog: true));

        Assert.Equal("unit_not_allowed_for_category", exception.Code);
        Assert.Equal(2, await db.Categories.CountAsync());
        Assert.Single(await db.Brands.ToListAsync());
        Assert.Empty(await db.Articles.ToListAsync());
        Assert.Empty(await db.Movements.ToListAsync());
        Assert.Empty(await db.HistoryLogs.ToListAsync());
        Assert.Equal(ImportBatchStatuses.PendingReview,
            (await db.ImportBatches.SingleAsync()).Status);
    }

    private static ArticleImportCommitService CreateCommitService(AppDbContext db) =>
        new(db, new InventoryScopeService(db), new InventoryAPI.Repositories.PessimisticLockRepository(db));

    private static ArticleImportBatchService CreateService(AppDbContext db) =>
        new(db, new InventoryScopeService(db));

    private static AppDbContext CreateDatabase()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static async Task SeedAsync(AppDbContext db)
    {
        db.Inventories.AddRange(
            new Inventory
            {
                Id = 1,
                InventoryName = "Catálogo maestro",
                CreationDate = new DateTime(2026, 1, 1),
                UserId = 1,
                Username = "admin",
                IsMaster = true,
                IsActive = true,
                CompanyId = 5
            },
            new Inventory
            {
                Id = 10,
                InventoryName = "Almacén principal",
                CreationDate = new DateTime(2026, 1, 1),
                UserId = 7,
                Username = "usuario",
                IsActive = true,
                CompanyId = 5
            });

        db.Warehouses.Add(new Warehouse
        {
            Id = 800,
            CompanyId = 5,
            InventoryId = 10,
            Code = "MAIN",
            Name = "Almacén principal",
            IsDefault = true,
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });

        db.Categories.AddRange(
            new Category
            {
                Id = 100,
                InventoryId = 1,
                CompanyId = 5,
                Name = "Tecnología",
                NameKey = "tecnologia",
                IsActive = true
            },
            new Category
            {
                Id = 101,
                InventoryId = 1,
                ParentCategoryId = 100,
                CompanyId = 5,
                Name = "Equipos",
                NameKey = "equipos",
                TrackingMode = "1",
                IsActive = true
            });

        db.Brands.Add(new Brand
        {
            Id = 200,
            InventoryId = 1,
            CategoryId = 101,
            CompanyId = 5,
            Name = "Acer",
            NameKey = "acer",
            IsActive = true
        });

        db.Suppliers.Add(new Supplier
        {
            Id = 300,
            InventoryId = 1,
            CompanyId = 5,
            Ruc = "20123456789",
            BusinessName = "Proveedor de prueba",
            IsActive = true
        });

        db.Parameters.AddRange(
            new Parameters
            {
                Id = 400, InventoryId = 1, CompanyId = 5,
                ParameterType = "Estado", Name = "Bueno"
            },
            new Parameters
            {
                Id = 500, InventoryId = 1, CompanyId = 5,
                ParameterType = "Condicion", Name = "Nuevo"
            },
            new Parameters
            {
                Id = 600, InventoryId = 1, CompanyId = 5,
                ParameterType = "Ubicacion", Name = "Almacén"
            });

        db.MeasurementUnits.Add(new MeasurementUnit
        {
            Id = 1,
            UnitName = "Unidad",
            Abbreviation = "UND"
        });

        db.CategoryMeasurementUnits.Add(new CategoryMeasurementUnit
        {
            Id = 1,
            CategoryId = 101,
            MeasurementUnitId = 1,
            CompanyId = 5
        });

        await db.SaveChangesAsync();
    }

    private static byte[] CreateWorkbook(
        string supplierRuc = "20123456789",
        string categoryPath = "Tecnología / Equipos",
        bool changeHeader = false,
        string articleStatus = "Bueno",
        string seriesStatus = "Bueno",
        string acquisitionUnit = "Unidad",
        string saleUnit = "Unidad",
        string stockInput = "2",
        int seriesCount = 2)
    {
        var builder = new ExcelWorkbookBuilder();
        using var workbook = builder.CreateWorkbook(new ExcelWorkbookDefinition(
            new ExcelWorkbookMetadata(
                ArticleExcelSchema.Version,
                ArticleExcelSchema.Module,
                new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
                "company-5-inventory-10")));

        var articles = workbook.Worksheets.Add(ArticleExcelSchema.ArticlesSheetName);
        for (var column = 1; column <= ArticleExcelSchema.ArticleHeaders.Length; column++)
        {
            articles.Cell(1, column).Value = ArticleExcelSchema.ArticleHeaders[column - 1];
        }

        if (changeHeader)
            articles.Cell(1, 1).Value = "Código incorrecto";

        SetText(articles, 2, 1, "ART-001");
        SetText(articles, 2, 2, "075000000001");
        SetText(articles, 2, 3, "Portátil de prueba");
        SetText(articles, 2, 4, "Modelo X");
        SetText(articles, 2, 5, categoryPath);
        SetText(articles, 2, 6, "Acer");
        SetText(articles, 2, 8, stockInput);
        SetText(articles, 2, 9, acquisitionUnit);
        SetText(articles, 2, 10, saleUnit);
        articles.Cell(2, 11).SetValue(1);
        SetText(articles, 2, 13, "S/.");
        SetText(articles, 2, 15, "S/.");
        SetText(articles, 2, 16, supplierRuc);
        SetText(articles, 2, 17, articleStatus);
        SetText(articles, 2, 18, "Nuevo");
        SetText(articles, 2, 19, "Almacén");
        SetText(articles, 2, 31, "Serializado");

        var series = workbook.Worksheets.Add(ArticleExcelSchema.SeriesSheetName);
        for (var column = 1; column <= ArticleExcelSchema.SeriesHeaders.Length; column++)
            series.Cell(1, column).Value = ArticleExcelSchema.SeriesHeaders[column - 1];

        for (var index = 0; index < seriesCount; index++)
        {
            var seriesRow = index + 2;
            SetText(series, seriesRow, 1, "ART-001");
            SetText(series, seriesRow, 2, "00001234567" + (8 + index).ToString(System.Globalization.CultureInfo.InvariantCulture));
            SetText(series, seriesRow, 3, "16 GB");
            SetText(series, seriesRow, 4, "512 GB");
            SetText(series, seriesRow, 9, seriesStatus);
        }

        return builder.Save(workbook);
    }

    private static void SetText(IXLWorksheet worksheet, int row, int column, string value)
    {
        worksheet.Cell(row, column).Value = value;
        worksheet.Cell(row, column).Style.NumberFormat.Format = "@";
    }

    private static Task<ArticleImportPreviewPage?> UploadAsync(
        ArticleImportBatchService service,
        byte[] workbook,
        bool canManageMasterCatalog = false) =>
        service.UploadAndAnalyzeAsync(
            new MemoryStream(workbook),
            "articulos.xlsx",
            inventoryId: 10,
            companyId: 5,
            userId: 7,
            isDeveloper: false,
            canManageMasterCatalog);
}
