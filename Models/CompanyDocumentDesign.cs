using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace InventoryAPI.Models;

/// <summary>One of up to four company-wide designs, each containing invoice and receipt layouts.</summary>
public sealed class CompanyDocumentDesign
{
    [Key] public int Id { get; set; }
    public int CompanyId { get; set; }
    [Required, MaxLength(80)] public string Name { get; set; } = string.Empty;
    [Required, Column(TypeName = "jsonb")] public string InvoiceTemplateJson { get; set; } = "{}";
    [Required, Column(TypeName = "jsonb")] public string ReceiptTemplateJson { get; set; } = "{}";
    public bool IsActiveForInvoice { get; set; }
    public bool IsActiveForReceipt { get; set; }
    public int Version { get; set; } = 1;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}