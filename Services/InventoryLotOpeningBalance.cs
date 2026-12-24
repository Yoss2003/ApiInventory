using InventoryAPI.Data;
using InventoryAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

/// <summary>
/// Converts an existing warehouse balance into an explicit, non-expiring opening lot
/// the first time the warehouse starts receiving lot-tracked stock for an article.
/// The adjustment is auditable but does not change Article.Stock or WarehouseStock.
/// </summary>
internal static class InventoryLotOpeningBalance
{
    public static async Task<InventoryLot?> EnsureAsync(
        AppDbContext db,
        int companyId,
        int warehouseId,
        int articleId,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        if (await db.InventoryLots.AnyAsync(x =>
            x.CompanyId == companyId && x.WarehouseId == warehouseId && x.ArticleId == articleId,
            cancellationToken))
            return null;

        var openingQuantity = await db.WarehouseStocks.AsNoTracking()
            .Where(x => x.CompanyId == companyId && x.WarehouseId == warehouseId && x.ArticleId == articleId)
            .Select(x => (decimal?)x.Quantity)
            .SingleOrDefaultAsync(cancellationToken) ?? 0m;

        if (openingQuantity <= 0m)
            return null;

        var lotCode = $"LEGACY-OPENING-{warehouseId}-{articleId}";
        var lot = new InventoryLot
        {
            CompanyId = companyId,
            WarehouseId = warehouseId,
            ArticleId = articleId,
            LotCode = lotCode,
            ReceivedQuantity = openingQuantity,
            AvailableQuantity = openingQuantity,
            CreatedAtUtc = nowUtc
        };

        var openingMovement = new Movement
        {
            CompanyId = companyId,
            ArticleId = articleId,
            WarehouseId = warehouseId,
            ActionId = 1,
            Amount = openingQuantity,
            MovementDate = nowUtc,
            Observation = "Registro inicial del producto: regularización de saldo previo al seguimiento por lotes; vencimiento y lote de origen desconocidos."
        };

        db.InventoryLots.Add(lot);
        db.Movements.Add(openingMovement);
        await db.SaveChangesAsync(cancellationToken);

        db.MovementLotAllocations.Add(new MovementLotAllocation
        {
            CompanyId = companyId,
            WarehouseId = warehouseId,
            InventoryLotId = lot.Id,
            MovementId = openingMovement.Id,
            LotCodeSnapshot = lot.LotCode,
            ManufacturedOnSnapshot = null,
            ExpiresOnSnapshot = null,
            Quantity = openingQuantity,
            Effect = "Receipt"
        });
        await db.SaveChangesAsync(cancellationToken);

        return lot;
    }
}
