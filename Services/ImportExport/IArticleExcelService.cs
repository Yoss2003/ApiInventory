namespace InventoryAPI.Services.ImportExport;

public sealed record ArticleExcelFile(byte[] Content, string FileName)
{
    public const string ContentType =
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
}

public interface IArticleExcelService
{
    Task<ArticleExcelFile?> CreateImportTemplateAsync(
        int inventoryId,
        int companyId,
        int userId,
        bool isDeveloper,
        CancellationToken cancellationToken = default);

    Task<ArticleExcelFile?> ExportArticlesAsync(
        int inventoryId,
        int companyId,
        int userId,
        bool isDeveloper,
        CancellationToken cancellationToken = default);
}
