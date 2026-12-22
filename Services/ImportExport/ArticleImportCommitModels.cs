namespace InventoryAPI.Services.ImportExport;

public sealed record ArticleImportCommittedArticle(int Id, string Code, string Name);

public sealed record ArticleImportCommitResult(
    Guid BatchId,
    DateTime CommittedAtUtc,
    int CreatedArticles,
    int CreatedSeries,
    int CreatedCategories,
    int CreatedBrands,
    int CreatedParameters,
    IReadOnlyList<ArticleImportCommittedArticle> Articles,
    bool WasAlreadyCommitted);

public interface IArticleImportCommitService
{
    Task<ArticleImportCommitResult?> CommitAsync(
        Guid batchId,
        int companyId,
        int userId,
        bool isDeveloper,
        bool canManageMasterCatalog,
        CancellationToken cancellationToken = default);
}
