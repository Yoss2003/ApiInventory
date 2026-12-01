namespace InventoryAPI.Services.ImportExport;

/// <summary>
/// Identifies the import/export contract that produced an Excel workbook.
/// This metadata is descriptive only; it is never an authorization mechanism.
/// </summary>
public sealed record ExcelWorkbookMetadata(
    string SchemaVersion,
    string Module,
    DateTimeOffset GeneratedAtUtc,
    string ContextId);

/// <summary>
/// A catalog column exposed as an Excel named range for list validations.
/// Values are displayed to the user; the API remains responsible for resolving them.
/// </summary>
public sealed record ExcelCatalogDefinition(
    string Key,
    string DisplayName,
    IReadOnlyCollection<string> Values);

/// <summary>
/// Describes the common sheets that the Excel engine adds to a workbook.
/// Module-specific sheets are added by the feature that consumes the builder.
/// </summary>
public sealed record ExcelWorkbookDefinition(
    ExcelWorkbookMetadata Metadata,
    IReadOnlyCollection<string>? Instructions = null,
    IReadOnlyCollection<ExcelCatalogDefinition>? Catalogs = null);
