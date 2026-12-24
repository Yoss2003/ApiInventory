using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models;

public sealed class MovementLotAllocation
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public int MovementId { get; set; }
    public int WarehouseId { get; set; }
    public int InventoryLotId { get; set; }
    [Required, MaxLength(80)] public string LotCodeSnapshot { get; set; } = string.Empty;
    public DateOnly? ManufacturedOnSnapshot { get; set; }
    public DateOnly? ExpiresOnSnapshot { get; set; }
    public decimal Quantity { get; set; }
    [Required, MaxLength(24)] public string Effect { get; set; } = string.Empty;
}
