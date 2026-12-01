namespace InventoryAPI.Services.ImportExport;

public sealed record ArticleImportDiagnostic(
    string Severity,
    string Code,
    string Field,
    string Message,
    int? RowNumber = null);

public sealed record ArticleImportReferenceCandidate(
    int Id,
    string DisplayValue,
    string? ContextValue = null);

public sealed record ArticleImportReferencePreview(
    string ReferenceType,
    string SubmittedValue,
    string Status,
    int? ResolvedId,
    string? MatchedValue,
    IReadOnlyList<string> Suggestions,
    IReadOnlyList<ArticleImportReferenceCandidate>? Candidates = null,
    string? ResolutionAction = null,
    int? TemplateId = null,
    IReadOnlyList<ArticleImportReferenceCandidate>? TemplateCandidates = null,
    string? TrackingMode = null,
    string? CategoryCreationMode = null,
    bool? IsReturnable = null);

public sealed record ArticleImportResolutionSelection(
    int RowNumber,
    string ReferenceType,
    string SubmittedValue,
    string Action,
    int? SelectedId = null,
    int? TemplateId = null,
    string? CategoryCreationMode = null,
    bool? IsReturnable = null);

public sealed record SaveArticleImportResolutionsRequest(
    IReadOnlyList<ArticleImportResolutionSelection> Resolutions);

public sealed record ArticleImportPreviewRow(
    int RowNumber,
    string Code,
    string Name,
    string Status,
    IReadOnlyList<ArticleImportDiagnostic> Issues,
    IReadOnlyList<ArticleImportReferencePreview> References);

public sealed record ArticleImportSummary(
    int TotalArticles,
    int TotalSeries,
    int ReadyRows,
    int ReviewRows,
    int BlockedRows,
    int InvalidRows,
    int WarningCount,
    int ErrorCount);

public sealed record ArticleImportPreviewPage(
    Guid BatchId,
    string Status,
    int InventoryId,
    string OriginalFileName,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc,
    bool CanManageMasterCatalog,
    bool ReusedExistingBatch,
    ArticleImportSummary Summary,
    int Page,
    int PageSize,
    int TotalPages,
    IReadOnlyList<ArticleImportPreviewRow> Articles,
    IReadOnlyList<ArticleImportDiagnostic> GlobalDiagnostics);

public sealed class ArticleImportValidationException(string code, string message)
    : Exception(message)
{
    public string Code { get; } = code;
}

public interface IArticleImportBatchService
{
    Task<ArticleImportPreviewPage?> UploadAndAnalyzeAsync(
        Stream workbookStream,
        string originalFileName,
        int inventoryId,
        int companyId,
        int userId,
        bool isDeveloper,
        bool canManageMasterCatalog,
        int page = 1,
        int pageSize = 50,
        CancellationToken cancellationToken = default);

    Task<ArticleImportPreviewPage?> GetPreviewAsync(
        Guid batchId,
        int companyId,
        int userId,
        bool isDeveloper,
        int page = 1,
        int pageSize = 50,
        CancellationToken cancellationToken = default);

    Task<ArticleImportPreviewPage?> SaveResolutionsAsync(
        Guid batchId,
        int companyId,
        int userId,
        bool isDeveloper,
        bool canManageMasterCatalog,
        SaveArticleImportResolutionsRequest request,
        int page = 1,
        int pageSize = 50,
        CancellationToken cancellationToken = default);

    Task<bool> CancelAsync(
        Guid batchId,
        int companyId,
        int userId,
        CancellationToken cancellationToken = default);
}

internal sealed class ArticleImportWorkbookData
{
    public ArticleImportWorkbookData() { }
    public List<ArticleImportArticleData> Articles { get; init; } = [];
    public List<ArticleImportSeriesData> Series { get; init; } = [];
}

internal sealed class ArticleImportArticleData
{
    public int RowNumber { get; init; }
    public string? Code { get; init; }
    public string? Barcode { get; init; }
    public string? Name { get; init; }
    public string? Model { get; init; }
    public string? CategoryPath { get; init; }
    public string? BrandName { get; init; }
    public string? Presentation { get; init; }
    public decimal? Stock { get; init; }
    public bool StockHasDecimalSeparator { get; init; }
    public string? AcquisitionUnit { get; init; }
    public string? SaleUnit { get; init; }
    public decimal? ConversionFactor { get; init; }
    public decimal? AcquisitionPrice { get; init; }
    public string? AcquisitionCurrency { get; init; }
    public decimal? SalePrice { get; init; }
    public string? SaleCurrency { get; init; }
    public string? SupplierRuc { get; init; }
    public string? StatusName { get; init; }
    public string? ConditionName { get; init; }
    public string? LocationName { get; init; }
    public DateTime? AcquisitionDate { get; init; }
    public DateTime? WarrantyEndDate { get; init; }
    public int? UsefulLifeMonths { get; init; }
    public string? FixedAsset { get; init; }
    public string? Observation { get; init; }
    public string?[] Attributes { get; init; } = new string?[6];
    public string? TrackingLabel { get; init; }
    public List<ArticleImportSeriesData> Series { get; init; } = [];
}

internal sealed class ArticleImportSeriesData
{
    public int RowNumber { get; init; }
    public string? ArticleCode { get; init; }
    public string? SerialNumber { get; init; }
    public string?[] Attributes { get; init; } = new string?[6];
    public string? StatusName { get; init; }
}

internal sealed class ArticleImportBatchSnapshot
{
    public ArticleImportBatchSnapshot() { }
    public bool CanManageMasterCatalog { get; init; }
    public List<ArticleImportResolutionSelection> Resolutions { get; init; } = [];
    public ArticleImportSummary Summary { get; init; } =
        new(0, 0, 0, 0, 0, 0, 0, 0);

    public List<ArticleImportPreviewRow> Rows { get; init; } = [];
    public List<ArticleImportDiagnostic> GlobalDiagnostics { get; init; } = [];
}
