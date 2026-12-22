using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models;

/// <summary>
/// Temporary, tenant-scoped staging record for an Excel import.
/// The workbook itself is not retained: normalized rows and their analysis are stored as JSONB.
/// </summary>
public sealed class ImportBatch
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    [StringLength(32)]
    public string Module { get; set; } = "articles";

    [Required]
    [StringLength(20)]
    public string SchemaVersion { get; set; } = "1.0";

    [Required]
    [StringLength(255)]
    public string OriginalFileName { get; set; } = string.Empty;

    [Required]
    [StringLength(64)]
    public string FileHashSha256 { get; set; } = string.Empty;

    [Required]
    [StringLength(32)]
    public string Status { get; set; } = ImportBatchStatuses.PendingReview;

    public int CompanyId { get; set; }
    public int InventoryId { get; set; }
    public int UserId { get; set; }

    public int TotalArticleRows { get; set; }
    public int TotalSeriesRows { get; set; }
    public int ReadyRows { get; set; }
    public int ReviewRows { get; set; }
    public int BlockedRows { get; set; }
    public int InvalidRows { get; set; }

    [Required]
    public string NormalizedDataJson { get; set; } = "{}";

    [Required]
    public string PreviewJson { get; set; } = "{}";

    public DateTime CreatedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? CancelledAtUtc { get; set; }

    public DateTime? CommittedAtUtc { get; set; }

    public string? CommitResultJson { get; set; }
}

public static class ImportBatchStatuses
{
    public const string PendingReview = "pending_review";
    public const string Cancelled = "cancelled";
    public const string Expired = "expired";
    public const string Committed = "committed";
}
