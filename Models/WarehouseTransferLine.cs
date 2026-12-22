namespace InventoryAPI.Models;
public sealed class WarehouseTransferLine { public int Id { get; set; } public int TransferId { get; set; } public int ArticleId { get; set; } public int? InventoryLotId { get; set; } public decimal Quantity { get; set; } }
