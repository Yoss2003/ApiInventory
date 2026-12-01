using System.Globalization;
using System.Text;
using ClosedXML.Excel;

namespace InventoryAPI.Services.ImportExport;

/// <summary>
/// Creates the shared workbook structure used by OmniStock import/export features.
/// Module-specific worksheets and validations are added by the consuming feature.
/// </summary>
public sealed class ExcelWorkbookBuilder
{
    public const string InstructionsSheetName = "INSTRUCCIONES";
    public const string CatalogsSheetName = "CATALOGOS";
    public const string ControlSheetName = "CONTROL";

    private const int FirstCatalogValueRow = 2;
    private const int ExcelMaximumRows = 1_048_576;
    private const int ExcelMaximumColumns = 16_384;

    private static readonly string[] DefaultInstructions =
    [
        "Completa únicamente las hojas de datos indicadas para este módulo.",
        "No cambies los nombres de las hojas ni los encabezados de las columnas.",
        "Los campos marcados como obligatorios deben contener un valor válido.",
        "Las listas desplegables muestran los catálogos disponibles al generar este archivo.",
        "Puedes escribir un valor que no aparezca en una lista; OmniStock lo revisará durante la vista previa.",
        "Los códigos, RUC y números de serie deben conservarse como texto."
    ];

    public XLWorkbook CreateWorkbook(ExcelWorkbookDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(definition.Metadata);

        ValidateMetadata(definition.Metadata);

        var workbook = new XLWorkbook();
        workbook.Properties.Title = $"OmniStock - {definition.Metadata.Module}";
        workbook.Properties.Subject = "Plantilla de importación y exportación OmniStock";
        workbook.Properties.Author = "OmniStock";

        AddInstructionsSheet(workbook, definition);
        AddCatalogsSheet(workbook, definition.Catalogs ?? []);
        AddControlSheet(workbook, definition.Metadata);

        return workbook;
    }

    public byte[] Build(ExcelWorkbookDefinition definition)
    {
        using var workbook = CreateWorkbook(definition);
        return Save(workbook);
    }

    public byte[] Save(IXLWorkbook workbook)
    {
        ArgumentNullException.ThrowIfNull(workbook);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Applies a list validation backed by a workbook-level named range.
    /// The catalog key is converted to the same stable range name used during creation.
    /// </summary>
    public void AddCatalogListValidation(
        IXLWorkbook workbook,
        IXLRange targetRange,
        string catalogKey)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        ArgumentNullException.ThrowIfNull(targetRange);

        var rangeName = GetCatalogRangeName(catalogKey);
        if (workbook.DefinedName(rangeName) is null)
        {
            throw new KeyNotFoundException(
                $"No existe el catálogo «{catalogKey}» en el libro de Excel.");
        }

        var validation = targetRange.CreateDataValidation();
        validation.List($"={rangeName}", inCellDropdown: true);
        validation.IgnoreBlanks = true;
        validation.ShowErrorMessage = true;
        // Warning lets users keep a value absent from the downloaded catalog;
        // the import preview will resolve or reject that proposal against live data.
        validation.ErrorStyle = XLErrorStyle.Warning;
        validation.ErrorTitle = "Valor fuera del catálogo";
        validation.ErrorMessage =
            "El valor no aparece en el catálogo descargado. Puedes conservarlo para que OmniStock lo revise en la vista previa.";
    }

    public static string GetCatalogRangeName(string catalogKey)
    {
        if (string.IsNullOrWhiteSpace(catalogKey))
            throw new ArgumentException("La clave del catálogo es obligatoria.", nameof(catalogKey));

        var normalized = catalogKey.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder();

        foreach (var character in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                continue;

            if (character is >= 'a' and <= 'z')
            {
                builder.Append(char.ToUpperInvariant(character));
            }
            else if (character is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                builder.Append(character);
            }
            else if (builder.Length > 0 && builder[^1] != '_')
            {
                builder.Append('_');
            }
        }

        var key = builder.ToString().Trim('_');
        if (key.Length == 0)
            throw new ArgumentException("La clave del catálogo no contiene caracteres válidos.", nameof(catalogKey));

        if (char.IsDigit(key[0]))
            key = $"_{key}";

        var rangeName = $"CAT_{key}";
        if (rangeName.Length > 255)
            throw new ArgumentException("La clave del catálogo es demasiado extensa.", nameof(catalogKey));

        return rangeName;
    }

    private static void ValidateMetadata(ExcelWorkbookMetadata metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata.SchemaVersion))
            throw new ArgumentException("La versión del esquema es obligatoria.", nameof(metadata));

        if (string.IsNullOrWhiteSpace(metadata.Module))
            throw new ArgumentException("El módulo es obligatorio.", nameof(metadata));

        if (string.IsNullOrWhiteSpace(metadata.ContextId))
            throw new ArgumentException("El contexto del libro es obligatorio.", nameof(metadata));
    }

    private static void AddInstructionsSheet(
        IXLWorkbook workbook,
        ExcelWorkbookDefinition definition)
    {
        var worksheet = workbook.Worksheets.Add(InstructionsSheetName);
        worksheet.Cell("A1").Value = "OMNISTOCK";
        worksheet.Cell("A2").Value = $"Plantilla de {ExcelSanitizer.SanitizeText(definition.Metadata.Module)}";
        worksheet.Cell("A4").Value = "INSTRUCCIONES";

        var instructions = (definition.Instructions is { Count: > 0 }
            ? definition.Instructions
            : DefaultInstructions).ToArray();

        for (var index = 0; index < instructions.Length; index++)
        {
            SetSafeText(worksheet.Cell(index + 5, 1), $"{index + 1}. {instructions[index]}");
        }

        worksheet.Range("A1:A2").Style.Font.Bold = true;
        worksheet.Cell("A4").Style.Font.Bold = true;
        worksheet.Column(1).Width = 110;
        worksheet.Column(1).Style.Alignment.WrapText = true;
    }

    private static void AddCatalogsSheet(
        IXLWorkbook workbook,
        IReadOnlyCollection<ExcelCatalogDefinition> catalogs)
    {
        var worksheet = workbook.Worksheets.Add(CatalogsSheetName);
        var usedRangeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (catalogs.Count == 0)
        {
            SetSafeText(worksheet.Cell(1, 1), "No hay catálogos disponibles.");
            worksheet.Column(1).Width = 36;
            return;
        }

        if (catalogs.Count > ExcelMaximumColumns)
            throw new ArgumentException("El libro contiene demasiados catálogos.", nameof(catalogs));

        var column = 1;
        foreach (var catalog in catalogs)
        {
            if (catalog is null)
                throw new ArgumentException("La definición del catálogo no puede ser nula.", nameof(catalogs));

            if (string.IsNullOrWhiteSpace(catalog.DisplayName))
                throw new ArgumentException("El nombre visible del catálogo es obligatorio.", nameof(catalogs));

            ArgumentNullException.ThrowIfNull(catalog.Values);

            var rangeName = GetCatalogRangeName(catalog.Key);
            if (!usedRangeNames.Add(rangeName))
            {
                throw new ArgumentException(
                    $"La clave «{catalog.Key}» genera un nombre de rango duplicado ({rangeName}).",
                    nameof(catalogs));
            }

            var values = catalog.Values
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (values.Length > ExcelMaximumRows - FirstCatalogValueRow + 1)
                throw new ArgumentException(
                    $"El catálogo «{catalog.DisplayName}» supera el límite de filas de Excel.",
                    nameof(catalogs));

            SetSafeText(worksheet.Cell(1, column), catalog.DisplayName);
            worksheet.Cell(1, column).Style.Font.Bold = true;

            for (var index = 0; index < values.Length; index++)
            {
                SetSafeText(worksheet.Cell(index + FirstCatalogValueRow, column), values[index]);
            }

            var lastValueRow = Math.Max(FirstCatalogValueRow, values.Length + FirstCatalogValueRow - 1);
            var catalogRange = worksheet.Range(
                FirstCatalogValueRow,
                column,
                lastValueRow,
                column);

            workbook.DefinedNames.Add(rangeName, catalogRange);
            worksheet.Column(column).Width = Math.Clamp(
                Math.Max(catalog.DisplayName.Length + 2, values.Select(value => value.Length).DefaultIfEmpty(12).Max() + 2),
                16,
                48);

            column++;
        }

        worksheet.SheetView.FreezeRows(1);
    }

    private static void AddControlSheet(
        IXLWorkbook workbook,
        ExcelWorkbookMetadata metadata)
    {
        var worksheet = workbook.Worksheets.Add(ControlSheetName);

        SetSafeText(worksheet.Cell("A1"), "METADATO");
        SetSafeText(worksheet.Cell("B1"), "VALOR");
        worksheet.Range("A1:B1").Style.Font.Bold = true;

        var rows = new (string Key, string Value)[]
        {
            ("SchemaVersion", metadata.SchemaVersion),
            ("Module", metadata.Module),
            ("GeneratedAtUtc", metadata.GeneratedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
            ("ContextId", metadata.ContextId)
        };

        for (var index = 0; index < rows.Length; index++)
        {
            SetSafeText(worksheet.Cell(index + 2, 1), rows[index].Key);
            SetSafeText(worksheet.Cell(index + 2, 2), rows[index].Value);
        }

        worksheet.Column(1).Width = 24;
        worksheet.Column(2).Width = 48;

        // Hidden/protected metadata prevents accidental edits only; the API must never
        // trust this sheet for authorization or tenant/inventory isolation.
        worksheet.Protect();
        worksheet.Visibility = XLWorksheetVisibility.VeryHidden;
    }

    private static void SetSafeText(IXLCell cell, string? value)
    {
        cell.Value = ExcelSanitizer.SanitizeText(value) ?? string.Empty;
        cell.Style.NumberFormat.Format = "@";
    }
}
