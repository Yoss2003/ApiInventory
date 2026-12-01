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
        bool changeHeader = false)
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
        articles.Cell(2, 8).SetValue(2);
        SetText(articles, 2, 9, "Unidad");
        SetText(articles, 2, 10, "Unidad");
        articles.Cell(2, 11).SetValue(1);
        SetText(articles, 2, 13, "S/.");
        SetText(articles, 2, 15, "S/.");
        SetText(articles, 2, 16, supplierRuc);
        SetText(articles, 2, 17, "Bueno");
        SetText(articles, 2, 18, "Nuevo");
        SetText(articles, 2, 19, "Almacén");
        SetText(articles, 2, 31, "Serializado");

        var series = workbook.Worksheets.Add(ArticleExcelSchema.SeriesSheetName);
        for (var column = 1; column <= ArticleExcelSchema.SeriesHeaders.Length; column++)
            series.Cell(1, column).Value = ArticleExcelSchema.SeriesHeaders[column - 1];

        SetText(series, 2, 1, "ART-001");
        SetText(series, 2, 2, "000012345678");
        SetText(series, 2, 3, "16 GB");
        SetText(series, 2, 4, "512 GB");
        SetText(series, 2, 9, "Bueno");

        SetText(series, 3, 1, "ART-001");
        SetText(series, 3, 2, "000012345679");
        SetText(series, 3, 3, "16 GB");
        SetText(series, 3, 4, "512 GB");
        SetText(series, 3, 9, "Bueno");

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
