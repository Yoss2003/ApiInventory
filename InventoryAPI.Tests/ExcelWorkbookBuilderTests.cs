using ClosedXML.Excel;
using InventoryAPI.Services.ImportExport;

namespace InventoryAPI.Tests;

public sealed class ExcelWorkbookBuilderTests
{
    private readonly ExcelWorkbookBuilder _builder = new();

    [Fact]
    public void CreateWorkbook_AddsInstructionsCatalogsAndProtectedControlSheet()
    {
        using var workbook = _builder.CreateWorkbook(CreateDefinition());

        Assert.Contains(ExcelWorkbookBuilder.InstructionsSheetName, workbook.Worksheets.Select(sheet => sheet.Name));
        Assert.Contains(ExcelWorkbookBuilder.CatalogsSheetName, workbook.Worksheets.Select(sheet => sheet.Name));
        Assert.Contains(ExcelWorkbookBuilder.ControlSheetName, workbook.Worksheets.Select(sheet => sheet.Name));

        var instructions = workbook.Worksheet(ExcelWorkbookBuilder.InstructionsSheetName);
        Assert.Equal("OMNISTOCK", instructions.Cell("A1").GetString());
        Assert.Contains(
            "1. No cambies los nombres de las hojas ni los encabezados.",
            instructions.CellsUsed().Select(cell => cell.GetString()));

        var catalogs = workbook.Worksheet(ExcelWorkbookBuilder.CatalogsSheetName);
        Assert.Equal("Categorías", catalogs.Cell("A1").GetString());
        Assert.Equal("Herramientas", catalogs.Cell("A2").GetString());
        Assert.Equal("Equipos eléctricos", catalogs.Cell("A3").GetString());
        Assert.NotNull(workbook.DefinedName("CAT_CATEGORIES"));

        var control = workbook.Worksheet(ExcelWorkbookBuilder.ControlSheetName);
        Assert.Equal(XLWorksheetVisibility.VeryHidden, control.Visibility);
        Assert.True(control.IsProtected);
        Assert.Equal("1.0", control.Cell("B2").GetString());
        Assert.Equal("articles", control.Cell("B3").GetString());
        Assert.Equal("company-10-inventory-20", control.Cell("B5").GetString());
    }

    [Fact]
    public void CreateWorkbook_StoresFormulaLikeCatalogValuesAsLiteralText()
    {
        var definition = CreateDefinition() with
        {
            Catalogs =
            [
                new ExcelCatalogDefinition(
                    "external_codes",
                    "Códigos externos",
                    ["=HYPERLINK(\"https://example.invalid\")"])
            ]
        };

        using var workbook = _builder.CreateWorkbook(definition);
        var cell = workbook.Worksheet(ExcelWorkbookBuilder.CatalogsSheetName).Cell("A2");

        Assert.Equal("=HYPERLINK(\"https://example.invalid\")", cell.GetString());
        Assert.False(cell.HasFormula);
    }

    [Fact]
    public void AddCatalogListValidation_UsesNamedRange()
    {
        using var workbook = _builder.CreateWorkbook(CreateDefinition());
        var articles = workbook.Worksheets.Add("ARTICULOS");
        var targetRange = articles.Range("C2:C20");

        _builder.AddCatalogListValidation(workbook, targetRange, "categories");

        var validation = targetRange.GetDataValidation();
        Assert.Equal(XLAllowedValues.List, validation.AllowedValues);
        Assert.True(validation.InCellDropdown);
        Assert.True(validation.IgnoreBlanks);
        Assert.True(validation.ShowErrorMessage);
        Assert.Equal(XLErrorStyle.Warning, validation.ErrorStyle);
    }

    [Fact]
    public void Build_ReturnsWorkbookThatCanBeOpenedAgain()
    {
        var content = _builder.Build(CreateDefinition());

        using var stream = new MemoryStream(content);
        using var workbook = new XLWorkbook(stream);

        Assert.NotEmpty(content);
        Assert.NotNull(workbook.Worksheet(ExcelWorkbookBuilder.InstructionsSheetName));
        Assert.NotNull(workbook.DefinedName("CAT_CATEGORIES"));
        Assert.Equal(XLWorksheetVisibility.VeryHidden, workbook.Worksheet(ExcelWorkbookBuilder.ControlSheetName).Visibility);
        Assert.True(workbook.Worksheet(ExcelWorkbookBuilder.ControlSheetName).IsProtected);
    }

    [Fact]
    public void CreateWorkbook_RejectsCatalogKeysThatResolveToSameNamedRange()
    {
        var definition = CreateDefinition() with
        {
            Catalogs =
            [
                new ExcelCatalogDefinition("categories", "Categorías", ["Herramientas"]),
                new ExcelCatalogDefinition("CATEGORIES", "Otras categorías", ["Repuestos"])
            ]
        };

        Assert.Throws<ArgumentException>(() => _builder.CreateWorkbook(definition));
    }

    [Fact]
    public void AddCatalogListValidation_RejectsUnknownCatalog()
    {
        using var workbook = _builder.CreateWorkbook(CreateDefinition());
        var articles = workbook.Worksheets.Add("ARTICULOS");

        Assert.Throws<KeyNotFoundException>(() =>
            _builder.AddCatalogListValidation(workbook, articles.Range("C2:C10"), "missing"));
    }

    [Fact]
    public void CreateWorkbook_StillCreatesCatalogSheetWhenCatalogListIsEmpty()
    {
        var definition = CreateDefinition() with { Catalogs = [] };

        using var workbook = _builder.CreateWorkbook(definition);

        Assert.Equal(
            "No hay catálogos disponibles.",
            workbook.Worksheet(ExcelWorkbookBuilder.CatalogsSheetName).Cell("A1").GetString());
    }

    private static ExcelWorkbookDefinition CreateDefinition() => new(
        new ExcelWorkbookMetadata(
            SchemaVersion: "1.0",
            Module: "articles",
            GeneratedAtUtc: new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
            ContextId: "company-10-inventory-20"),
        Instructions:
        [
            "No cambies los nombres de las hojas ni los encabezados.",
            "Completa los campos obligatorios."
        ],
        Catalogs:
        [
            new ExcelCatalogDefinition(
                "categories",
                "Categorías",
                ["Herramientas", "Equipos eléctricos"])
        ]);
}

