using System.ComponentModel.DataAnnotations;
namespace InventoryAPI.Models;
public sealed class Warehouse { public int Id { get; set; } public int CompanyId { get; set; } public int InventoryId { get; set; } [Required, StringLength(32)] public string Code { get; set; } = ""; [Required, StringLength(120)] public string Name { get; set; } = ""; [StringLength(500)] public string? Address { get; set; } public bool IsDefault { get; set; } public bool IsActive { get; set; } = true; public DateTime CreatedAtUtc { get; set; } public DateTime UpdatedAtUtc { get; set; } }
