namespace InventoryAPI.Models;

/// <summary>Immutable sale-to-lot traceability record. The lot itself remains the source of current availability.</summary>
public sealed class SaleDetailLotAllocation
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public int SaleId { get; set; }
    public int SaleDetailId { get; set; }
    public int WarehouseId { get; set; }
    public int InventoryLotId { get; set; }
    public string LotCodeSnapshot { get; set; } = "";
    public DateOnly? ManufacturedOnSnapshot { get; set; }
    public DateOnly? ExpiresOnSnapshot { get; set; }
    public decimal Quantity { get; set; }
}
