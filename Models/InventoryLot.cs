using System.ComponentModel.DataAnnotations;
namespace InventoryAPI.Models;
public sealed class InventoryLot { public int Id { get; set; } public int CompanyId { get; set; } public int WarehouseId { get; set; } public int ArticleId { get; set; } [Required, StringLength(80)] public string LotCode { get; set; } = ""; public DateOnly? ManufacturedOn { get; set; } public DateOnly? ExpiresOn { get; set; } public decimal ReceivedQuantity { get; set; } public decimal AvailableQuantity { get; set; } public DateTime CreatedAtUtc { get; set; } }
