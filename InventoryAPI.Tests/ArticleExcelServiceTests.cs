using ClosedXML.Excel;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Services;
using InventoryAPI.Services.ImportExport;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class ArticleExcelServiceTests
{
    [Fact]
    public async Task CreateImportTemplateAsync_UsesCurrentCatalogsAndRequiresWriteAccess()
    {
        await using var db = await CreateSeededDatabaseAsync();
        var service = CreateService(db);

        var file = await service.CreateImportTemplateAsync(
            inventoryId: 10, companyId: 5, userId: 7, isDeveloper: false);

        Assert.NotNull(file);
        Assert.Equal(ArticleExcelFile.ContentType, file.ContentTypeForTest());

        using var stream = new MemoryStream(file.Content);
        using var workbook = new XLWorkbook(stream);

        var articles = workbook.Worksheet("ARTICULOS");
        Assert.Equal("Categoría*", articles.Cell(1, 5).GetString());
        Assert.Equal(XLAllowedValues.List, articles.Cell("E2").GetDataValidation().AllowedValues);
        Assert.Equal(
            XLErrorStyle.Warning,
            articles.Cell("E2").GetDataValidation().ErrorStyle);

        var catalogs = workbook.Worksheet(ExcelWorkbookBuilder.CatalogsSheetName);
        Assert.Equal("Categorías", catalogs.Cell(1, 1).GetString());
        Assert.Contains(
            "Tecnología / Equipos",
            catalogs.Column(1).CellsUsed().Skip(1).Select(cell => cell.GetString()));

        var denied = await service.CreateImportTemplateAsync(
            inventoryId: 10, companyId: 5, userId: 8, isDeveloper: false);
        Assert.Null(denied);
    }

    [Fact]
    public async Task ExportArticlesAsync_ExportsOnlyAccessibleInventoryAndIncludesSerialSheet()
    {
        await using var db = await CreateSeededDatabaseAsync();
        var service = CreateService(db);

        var file = await service.ExportArticlesAsync(
            inventoryId: 10, companyId: 5, userId: 7, isDeveloper: false);

        Assert.NotNull(file);
        using var stream = new MemoryStream(file.Content);
        using var workbook = new XLWorkbook(stream);

        var articles = workbook.Worksheet("ARTICULOS");
        Assert.Equal("SER-001", articles.Cell(2, 1).GetString());
        Assert.Equal("Tecnología / Equipos", articles.Cell(2, 5).GetString());
        Assert.Equal("Acer", articles.Cell(2, 6).GetString());
        Assert.Equal("20123456789", articles.Cell(2, 16).GetString());
        Assert.Equal("Bueno", articles.Cell(2, 17).GetString());
        Assert.Equal("Serializado", articles.Cell(2, 31).GetString());

        var serials = workbook.Worksheet("SERIES");
        Assert.Equal("SER-001", serials.Cell(2, 1).GetString());
        Assert.Equal("SN-0001", serials.Cell(2, 2).GetString());
        Assert.Equal("16 GB", serials.Cell(2, 3).GetString());

        var denied = await service.ExportArticlesAsync(
            inventoryId: 10, companyId: 5, userId: 8, isDeveloper: false);
        Assert.Null(denied);
    }

    private static ArticleExcelService CreateService(AppDbContext db) =>
        new(db, new InventoryScopeService(db), new ExcelWorkbookBuilder());

    private static async Task<AppDbContext> CreateSeededDatabaseAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new AppDbContext(options);

        db.Inventories.AddRange(
            new Inventory
            {
                Id = 1,
                InventoryName = "Maestro",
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
                NameKey = "TECNOLOGIA",
                IsActive = true
            },
            new Category
            {
                Id = 101,
                InventoryId = 1,
                ParentCategoryId = 100,
                CompanyId = 5,
                Name = "Equipos",
                NameKey = "EQUIPOS",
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
            NameKey = "ACER",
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

        db.Articles.Add(new Article
        {
            InventoryId = 10,
            CompanyId = 5,
            CategoryId = 101,
            BrandId = 200,
            SupplierId = 300,
            StatusId = 400,
            ConditionId = 500,
            LocationId = 600,
            Code = "SER-001",
            Barcode = "750000000001",
            Name = "Portátil de prueba",
            Model = "Modelo X",
            Tracking = TrackingMode.Serialized,
            Stock = 1,
            MeasurementUnit = "Unidad",
            AcquisitionUnit = "Unidad",
            SaleUnit = "Unidad",
            ConversionFactor = 1,
            AcquisitionPrice = 1200,
            AcquisitionCurrency = "S/.",
            SalePrice = 1500,
            SaleCurrency = "S/.",
            AcquisitionDate = new DateTime(2026, 10, 15),
            WarrantyEndDate = new DateTime(2027, 10, 15),
            UsefulLifeMonths = 36,
            FixedAsset = "AF-001",
            Observation = "Equipo de prueba",
            ActionId = 1,
            RegistrationDate = new DateTime(2026, 10, 15),
            IsActive = true,
            Details =
            [
                new ArticleDetails
                {
                    SerialNumber = "SN-0001",
                    Attr1 = "16 GB",
                    Attr2 = "512 GB",
                    StatusId = 400,
                    RegistrationDate = new DateTime(2026, 10, 15),
                    IsActive = true
                }
            ]
        });

        await db.SaveChangesAsync();
        return db;
    }

    private static string ContentTypeForTest(this ArticleExcelFile file) =>
        ArticleExcelFile.ContentType;
}
