namespace InventoryAPI.Models;
public sealed class WarehouseStock { public int Id { get; set; } public int CompanyId { get; set; } public int WarehouseId { get; set; } public int ArticleId { get; set; } public decimal Quantity { get; set; } public DateTime UpdatedAtUtc { get; set; } }
