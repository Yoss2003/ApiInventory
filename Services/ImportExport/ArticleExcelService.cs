using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services.ImportExport;

/// <summary>
/// Creates article templates and exports using the authenticated user's inventory scope.
/// Catalog values are read from the database each time a workbook is generated.
/// </summary>
public sealed class ArticleExcelService(
    AppDbContext db,
    IInventoryScopeService inventoryScope,
    ExcelWorkbookBuilder workbookBuilder) : IArticleExcelService
{
    private const int TemplateDataRows = 5_000;
    private const string ArticlesSheetName = "ARTICULOS";
    private const string SeriesSheetName = "SERIES";

    private static readonly string[] ArticleHeaders =
    [
        "Código / SKU*",
        "Código de barras",
        "Nombre*",
        "Modelo*",
        "Categoría*",
        "Marca*",
        "Presentación",
        "Stock*",
        "Unidad de adquisición*",
        "Unidad de stock / venta*",
        "Factor de conversión*",
        "Precio de compra",
        "Moneda de compra",
        "Precio de venta",
        "Moneda de venta",
        "RUC del proveedor",
        "Estado",
        "Condición",
        "Ubicación",
        "Fecha de adquisición",
        "Fin de garantía",
        "Vida útil (meses)",
        "Activo fijo",
        "Observaciones",
        "Atributo 1",
        "Atributo 2",
        "Atributo 3",
        "Atributo 4",
        "Atributo 5",
        "Atributo 6",
        "Tipo de seguimiento (informativo)"
    ];

    private static readonly string[] SeriesHeaders =
    [
        "Código / SKU del artículo*",
        "Número de serie*",
        "Atributo 1",
        "Atributo 2",
        "Atributo 3",
        "Atributo 4",
        "Atributo 5",
        "Atributo 6",
        "Estado"
    ];

    private static readonly double[] ArticleColumnWidths =
    [
        22, 20, 34, 22, 32, 24, 22, 14, 22, 24, 20, 18, 18, 18, 18,
        18, 18, 18, 20, 20, 20, 18, 20, 34, 22, 22, 22, 22, 22, 22, 28
    ];

    private static readonly double[] SeriesColumnWidths =
        [24, 26, 22, 22, 22, 22, 22, 22, 20];

    public async Task<ArticleExcelFile?> CreateImportTemplateAsync(
        int inventoryId,
        int companyId,
        int userId,
        bool isDeveloper,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveInventoryContextAsync(
            inventoryId, companyId, userId, isDeveloper, requireWrite: true, cancellationToken);
        if (context is null) return null;

        var catalogs = await LoadCatalogsAsync(
            inventoryId, companyId, context.MasterInventoryId, cancellationToken);
        var workbook = workbookBuilder.CreateWorkbook(
            CreateWorkbookDefinition(companyId, inventoryId, catalogs));

        AddArticleTemplate(workbook, catalogs);
        AddSeriesTemplate(workbook, catalogs);

        var content = workbookBuilder.Save(workbook);
        workbook.Dispose();

        return new ArticleExcelFile(
            content,
            CreateFileName("plantilla_articulos", inventoryId));
    }

    public async Task<ArticleExcelFile?> ExportArticlesAsync(
        int inventoryId,
        int companyId,
        int userId,
        bool isDeveloper,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveInventoryContextAsync(
            inventoryId, companyId, userId, isDeveloper, requireWrite: false, cancellationToken);
        if (context is null) return null;

        var catalogs = await LoadCatalogsAsync(
            inventoryId, companyId, context.MasterInventoryId, cancellationToken);

        var articles = await db.Articles.AsNoTracking()
            .Where(article =>
                article.CompanyId == companyId &&
                article.InventoryId == inventoryId &&
                article.IsActive)
            .Include(article => article.Details.Where(detail => detail.IsActive))
            .OrderBy(article => article.Code)
            .ToListAsync(cancellationToken);

        var workbook = workbookBuilder.CreateWorkbook(
            CreateWorkbookDefinition(companyId, inventoryId, catalogs));

        var articlesSheet = workbook.Worksheets.Add(ArticlesSheetName);
        InitializeWorksheet(articlesSheet, ArticleHeaders, ArticleColumnWidths);
        for (var index = 0; index < articles.Count; index++)
        {
            WriteArticleRow(articlesSheet, index + 2, articles[index], catalogs);
        }
        ConfigureArticleColumnFormats(articlesSheet);
        ApplyAutoFilter(articlesSheet, ArticleHeaders.Length, articles.Count + 1);

        var seriesSheet = workbook.Worksheets.Add(SeriesSheetName);
        InitializeWorksheet(seriesSheet, SeriesHeaders, SeriesColumnWidths);

        var seriesRow = 2;
        foreach (var article in articles)
        {
            var activeDetails = article.Details
                .Where(detail => detail.IsActive)
                .OrderBy(detail => detail.SerialNumber)
                .ToList();

            foreach (var detail in activeDetails)
            {
                WriteSeriesRow(seriesSheet, seriesRow++, article.Code, detail, catalogs);
            }

            // Preserve the legacy primary serial when an old record has no detail rows.
            if (activeDetails.Count == 0 &&
                article.Tracking == TrackingMode.Serialized &&
                !string.IsNullOrWhiteSpace(article.SerialNumber))
            {
                SetText(seriesSheet.Cell(seriesRow, 1), article.Code);
                SetText(seriesSheet.Cell(seriesRow, 2), article.SerialNumber);
                seriesRow++;
            }
        }

        ApplyAutoFilter(seriesSheet, SeriesHeaders.Length, Math.Max(1, seriesRow - 1));
        workbook.Dispose();

        return new ArticleExcelFile(
            workbookBuilder.Save(workbookBuilder.CreateWorkbook(
                CreateWorkbookDefinition(companyId, inventoryId, catalogs))),
            CreateFileName("exportacion_articulos", inventoryId));
    }

    private async Task<InventoryContext?> ResolveInventoryContextAsync(
        int inventoryId,
        int companyId,
        int userId,
        bool isDeveloper,
        bool requireWrite,
        CancellationToken cancellationToken)
    {
        if (inventoryId <= 0 || companyId <= 0 || userId <= 0)
            return null;

        var inventoryExists = await db.Inventories.AsNoTracking().AnyAsync(inventory =>
            inventory.Id == inventoryId &&
            inventory.CompanyId == companyId &&
            inventory.IsActive &&
            !inventory.IsMaster,
            cancellationToken);

        if (!inventoryExists) return null;

        var hasAccess = await inventoryScope
            .GetAccessibleInventoryIds(companyId, userId, isDeveloper, requireWrite)
            .AnyAsync(id => id == inventoryId, cancellationToken);

        if (!hasAccess) return null;

        var masterId = await inventoryScope.GetActiveMasterInventoryIdAsync(companyId, cancellationToken);
        return new InventoryContext(masterId ?? 0);
    }

    private async Task<ArticleExcelCatalogs> LoadCatalogsAsync(
        int inventoryId,
        int companyId,
        int masterInventoryId,
        CancellationToken cancellationToken)
    {
        var categories = await db.Categories.AsNoTracking()
            .Where(category =>
                category.CompanyId == companyId &&
                (category.InventoryId == inventoryId ||
                 (masterInventoryId > 0 && category.InventoryId == masterInventoryId)))
            .ToListAsync(cancellationToken);

        var brands = await db.Brands.AsNoTracking()
            .Where(brand => brand.CompanyId == companyId)
            .ToListAsync(cancellationToken);

        var suppliers = await db.Suppliers.AsNoTracking()
            .Where(supplier => supplier.CompanyId == companyId)
            .ToListAsync(cancellationToken);

        // Only the three parameter families used by the article form are exposed.
        // API keys, tokens and other private parameters are never included.
        var parameters = await db.Parameters.AsNoTracking()
            .Where(parameter =>
                parameter.CompanyId == companyId &&
                (parameter.InventoryId == 0 ||
                 (masterInventoryId > 0 && parameter.InventoryId == masterInventoryId)))
            .ToListAsync(cancellationToken);

        var units = await db.MeasurementUnits.AsNoTracking()
            .OrderBy(unit => unit.UnitName)
            .Select(unit => unit.UnitName)
            .ToListAsync(cancellationToken);

        var categoryNames = BuildCategoryNames(categories);
        var categoriesForSelection = categories
            .Where(category => category.IsActive && category.ParentCategoryId.HasValue)
            .Select(category => categoryNames.GetValueOrDefault(category.Id, category.Name));

        var catalogDefinitions = new ExcelCatalogDefinition[]
        {
            new("categories", "Categorías", DistinctValues(categoriesForSelection)),
            new("brands", "Marcas", DistinctValues(brands.Where(brand => brand.IsActive).Select(brand => brand.Name))),
            new("suppliers_ruc", "RUC de proveedores", DistinctValues(
                suppliers.Where(supplier => supplier.IsActive).Select(supplier => supplier.Ruc))),
            new("statuses", "Estados", ParameterValues(parameters, "ESTADO")),
            new("conditions", "Condiciones", ParameterValues(parameters, "CONDICION")),
            new("locations", "Ubicaciones", ParameterValues(parameters, "UBICACION")),
            new("units", "Unidades de medida", DistinctValues(units))
        };

        return new ArticleExcelCatalogs(
            categoryNames,
            brands.ToDictionary(brand => brand.Id),
            suppliers.ToDictionary(supplier => supplier.Id),
            parameters.ToDictionary(parameter => parameter.Id),
            catalogDefinitions);
    }

    private static ExcelWorkbookDefinition CreateWorkbookDefinition(
        int companyId,
        int inventoryId,
        ArticleExcelCatalogs catalogs) =>
        new(
            new ExcelWorkbookMetadata(
                SchemaVersion: "1.0",
                Module: "articles",
                GeneratedAtUtc: DateTimeOffset.UtcNow,
                ContextId: $"company-{companyId}-inventory-{inventoryId}"),
            Instructions:
            [
                "Edita únicamente las hojas ARTICULOS y SERIES; no cambies sus nombres ni los encabezados.",
                "Las columnas marcadas con * son obligatorias. Cuando no exista un modelo, escribe «Sin modelo».",
                "Los catálogos se consultan desde OmniStock al generar el archivo; no son una copia fija del sistema.",
                "Puedes conservar una propuesta que no aparezca en una lista; OmniStock deberá revisarla antes de crear o relacionar datos.",
                "La categoría determina el tipo de seguimiento y las etiquetas de atributos. El campo de seguimiento es informativo.",
                "La marca debe pertenecer a la categoría elegida y las unidades deben estar permitidas para esa categoría.",
                "Para artículos serializados, registra una fila por unidad en SERIES y verifica que la cantidad coincida con el stock.",
                "Los códigos, RUC y números de serie se manejan como texto para conservar ceros iniciales.",
                "No incluyas rutas de archivos ni enlaces de imágenes; los archivos multimedia se gestionan desde OmniStock."
            ],
            Catalogs: catalogs.Definitions);

    private void AddArticleTemplate(IXLWorkbook workbook, ArticleExcelCatalogs catalogs)
    {
        var worksheet = workbook.Worksheets.Add(ArticlesSheetName);
        InitializeWorksheet(worksheet, ArticleHeaders, ArticleColumnWidths);
        ConfigureArticleColumnFormats(worksheet);
        ApplyAutoFilter(worksheet, ArticleHeaders.Length, TemplateDataRows + 1);

        var lastRow = TemplateDataRows + 1;
        workbookBuilder.AddCatalogListValidation(workbook, worksheet.Range(2, 5, lastRow, 5), "categories");
        workbookBuilder.AddCatalogListValidation(workbook, worksheet.Range(2, 6, lastRow, 6), "brands");
        workbookBuilder.AddCatalogListValidation(workbook, worksheet.Range(2, 9, lastRow, 9), "units");
        workbookBuilder.AddCatalogListValidation(workbook, worksheet.Range(2, 10, lastRow, 10), "units");
        workbookBuilder.AddCatalogListValidation(workbook, worksheet.Range(2, 16, lastRow, 16), "suppliers_ruc");
        workbookBuilder.AddCatalogListValidation(workbook, worksheet.Range(2, 17, lastRow, 17), "statuses");
        workbookBuilder.AddCatalogListValidation(workbook, worksheet.Range(2, 18, lastRow, 18), "conditions");
        workbookBuilder.AddCatalogListValidation(workbook, worksheet.Range(2, 19, lastRow, 19), "locations");
    }

    private void AddSeriesTemplate(IXLWorkbook workbook, ArticleExcelCatalogs catalogs)
    {
        var worksheet = workbook.Worksheets.Add(SeriesSheetName);
        InitializeWorksheet(worksheet, SeriesHeaders, SeriesColumnWidths);
        ApplyAutoFilter(worksheet, SeriesHeaders.Length, TemplateDataRows + 1);
        workbookBuilder.AddCatalogListValidation(
            workbook,
            worksheet.Range(2, 9, TemplateDataRows + 1, 9),
            "statuses");
        worksheet.Column(1).Style.NumberFormat.Format = "@";
        worksheet.Column(2).Style.NumberFormat.Format = "@";
    }

    private static void InitializeWorksheet(
        IXLWorksheet worksheet,
        IReadOnlyList<string> headers,
        IReadOnlyList<double> columnWidths)
    {
        worksheet.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        for (var index = 0; index < headers.Count; index++)
        {
            SetText(worksheet.Cell(1, index + 1), headers[index]);
            worksheet.Column(index + 1).Width = columnWidths[index];
            worksheet.Column(index + 1).Style.NumberFormat.Format = "@";
        }

        var header = worksheet.Range(1, 1, 1, headers.Count);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#E8EEF5");
        header.Style.Alignment.WrapText = true;
        header.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        header.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        header.Style.Border.BottomBorderColor = XLColor.FromHtml("#9EADBD");
        worksheet.Row(1).Height = 34;
        worksheet.SheetView.FreezeRows(1);
    }

    private static void ConfigureArticleColumnFormats(IXLWorksheet worksheet)
    {
        foreach (var column in new[] { 8, 11, 12, 14 })
            worksheet.Column(column).Style.NumberFormat.Format = "0.00";

        worksheet.Column(22).Style.NumberFormat.Format = "0";
        worksheet.Column(20).Style.NumberFormat.Format = "dd/mm/yyyy";
        worksheet.Column(21).Style.NumberFormat.Format = "dd/mm/yyyy";
    }

    private static void ApplyAutoFilter(IXLWorksheet worksheet, int columnCount, int lastRow)
    {
        worksheet.Range(1, 1, Math.Max(1, lastRow), columnCount).SetAutoFilter();
    }

    private static void WriteArticleRow(
        IXLWorksheet worksheet,
        int row,
        Article article,
        ArticleExcelCatalogs catalogs)
    {
        SetText(worksheet.Cell(row, 1), article.Code);
        SetText(worksheet.Cell(row, 2), article.Barcode);
        SetText(worksheet.Cell(row, 3), article.Name);
        SetText(worksheet.Cell(row, 4), article.Model);
        SetText(worksheet.Cell(row, 5),
            catalogs.CategoryNames.GetValueOrDefault(article.CategoryId, $"Categoría #{article.CategoryId}"));
        SetText(worksheet.Cell(row, 6),
            article.BrandId.HasValue && catalogs.BrandsById.TryGetValue(article.BrandId.Value, out var brand)
                ? brand.Name : null);
        SetText(worksheet.Cell(row, 7), article.Presentation);
        worksheet.Cell(row, 8).SetValue(article.Stock);
        SetText(worksheet.Cell(row, 9), article.AcquisitionUnit);
        SetText(worksheet.Cell(row, 10), article.SaleUnit ?? article.MeasurementUnit);
        SetNullableDecimal(worksheet.Cell(row, 11), article.ConversionFactor);
        SetNullableDecimal(worksheet.Cell(row, 12), article.AcquisitionPrice);
        SetText(worksheet.Cell(row, 13), article.AcquisitionCurrency);
        SetNullableDecimal(worksheet.Cell(row, 14), article.SalePrice);
        SetText(worksheet.Cell(row, 15), article.SaleCurrency);
        SetText(worksheet.Cell(row, 16),
            article.SupplierId.HasValue && catalogs.SuppliersById.TryGetValue(article.SupplierId.Value, out var supplier)
                ? supplier.Ruc : null);
        SetText(worksheet.Cell(row, 17), GetParameterName(article.StatusId, catalogs.ParametersById));
        SetText(worksheet.Cell(row, 18), GetParameterName(article.ConditionId, catalogs.ParametersById));
        SetText(worksheet.Cell(row, 19), GetParameterName(article.LocationId, catalogs.ParametersById));
        SetNullableDate(worksheet.Cell(row, 20), article.AcquisitionDate);
        SetNullableDate(worksheet.Cell(row, 21), article.WarrantyEndDate);
        if (article.UsefulLifeMonths.HasValue)
            worksheet.Cell(row, 22).SetValue(article.UsefulLifeMonths.Value);
        SetText(worksheet.Cell(row, 23), article.FixedAsset);
        SetText(worksheet.Cell(row, 24), article.Observation);

        for (var attribute = 1; attribute <= 6; attribute++)
            SetText(worksheet.Cell(row, 24 + attribute), ReadAttribute(article.Characteristics, attribute));

        SetText(worksheet.Cell(row, 31), GetTrackingLabel(article.Tracking));
    }

    private static void WriteSeriesRow(
        IXLWorksheet worksheet,
        int row,
        string articleCode,
        ArticleDetails detail,
        ArticleExcelCatalogs catalogs)
    {
        SetText(worksheet.Cell(row, 1), articleCode);
        SetText(worksheet.Cell(row, 2), detail.SerialNumber);
        SetText(worksheet.Cell(row, 3), detail.Attr1);
        SetText(worksheet.Cell(row, 4), detail.Attr2);
        SetText(worksheet.Cell(row, 5), detail.Attr3);
        SetText(worksheet.Cell(row, 6), detail.Attr4);
        SetText(worksheet.Cell(row, 7), detail.Attr5);
        SetText(worksheet.Cell(row, 8), detail.Attr6);
        SetText(worksheet.Cell(row, 9), GetParameterName(detail.StatusId, catalogs.ParametersById));
    }

    private static string? GetParameterName(
        int? parameterId,
        IReadOnlyDictionary<int, Parameters> parameters) =>
        parameterId.HasValue && parameters.TryGetValue(parameterId.Value, out var parameter)
            ? parameter.Name
            : null;

    private static string GetTrackingLabel(TrackingMode tracking) => tracking switch
    {
        TrackingMode.Standard => "Estándar",
        TrackingMode.Serialized => "Serializado",
        TrackingMode.Bulk => "A granel",
        _ => tracking.ToString()
    };

    private static string? ReadAttribute(string? characteristics, int index)
    {
        if (string.IsNullOrWhiteSpace(characteristics)) return null;

        try
        {
            using var document = JsonDocument.Parse(characteristics);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!document.RootElement.TryGetProperty($"attr{index}", out var value) &&
                !document.RootElement.TryGetProperty($"Attr{index}", out value))
                return null;

            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<int, string> BuildCategoryNames(IReadOnlyCollection<Category> categories)
    {
        var byId = categories.ToDictionary(category => category.Id);
        var resolved = new Dictionary<int, string>();

        foreach (var category in categories)
            resolved[category.Id] = ResolveCategoryName(category, byId, resolved, []);

        return resolved;
    }

    private static string ResolveCategoryName(
        Category category,
        IReadOnlyDictionary<int, Category> byId,
        IDictionary<int, string> resolved,
        HashSet<int> visiting)
    {
        if (resolved.TryGetValue(category.Id, out var known)) return known;

        var name = category.Name.Trim();
        if (!visiting.Add(category.Id)) return name;

        if (category.ParentCategoryId is int parentId && byId.TryGetValue(parentId, out var parent))
            name = $"{ResolveCategoryName(parent, byId, resolved, visiting)} / {name}";

        visiting.Remove(category.Id);
        resolved[category.Id] = name;
        return name;
    }

    private static IReadOnlyCollection<string> ParameterValues(
        IEnumerable<Parameters> parameters,
        string requiredType) =>
        DistinctValues(parameters
            .Where(parameter => NormalizeParameterType(parameter.ParameterType) == requiredType)
            .Select(parameter => parameter.Name));

    private static string NormalizeParameterType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var normalized = value.Normalize(NormalizationForm.FormD);
        return string.Concat(normalized
            .Where(character =>
                CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark &&
                char.IsLetterOrDigit(character)))
            .ToUpperInvariant();
    }

    private static IReadOnlyCollection<string> DistinctValues(IEnumerable<string?> values) =>
        values.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string CreateFileName(string prefix, int inventoryId) =>
        $"omnistock_{prefix}_inv{inventoryId}_{DateTime.UtcNow:yyyyMMdd}.xlsx";

    private static void SetText(IXLCell cell, string? value)
    {
        cell.Value = ExcelSanitizer.SanitizeText(value) ?? string.Empty;
        cell.Style.NumberFormat.Format = "@";
    }

    private static void SetNullableDecimal(IXLCell cell, decimal? value)
    {
        if (!value.HasValue) return;
        cell.SetValue(value.Value);
        cell.Style.NumberFormat.Format = "0.00";
    }

    private static void SetNullableDate(IXLCell cell, DateTime? value)
    {
        if (!value.HasValue) return;
        cell.SetValue(value.Value);
        cell.Style.NumberFormat.Format = "dd/mm/yyyy";
    }

    private sealed record InventoryContext(int MasterInventoryId);

    private sealed record ArticleExcelCatalogs(
        IReadOnlyDictionary<int, string> CategoryNames,
        IReadOnlyDictionary<int, Brand> BrandsById,
        IReadOnlyDictionary<int, Supplier> SuppliersById,
        IReadOnlyDictionary<int, Parameters> ParametersById,
        IReadOnlyCollection<ExcelCatalogDefinition> Definitions);
}
