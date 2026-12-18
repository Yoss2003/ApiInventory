using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
namespace InventoryAPI.Models;
public sealed class DocumentPrintTemplate
{
    [Key] public int Id { get; set; }
    public int CompanyId { get; set; }
    [Required, MaxLength(2)] public string DocumentType { get; set; } = "01";
    [Required, Column(TypeName = "jsonb")] public string TemplateJson { get; set; } = "{}";
    public int Version { get; set; } = 1;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}