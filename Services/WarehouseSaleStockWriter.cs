using InventoryAPI.Data;
using InventoryAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

/// <summary>
/// Applies a physical stock delta to the selected warehouse and aggregate Article.Stock atomically.
/// Every operational stock writer uses this path; the PostgreSQL compatibility trigger is bypassed.
/// </summary>
internal static class WarehouseSaleStockWriter
{
    internal sealed record StockDeltaResult(bool Success, int? WarehouseId, string? Error);

    public static async Task<decimal?> GetAvailableQuantityAsync(
        AppDbContext db,
        Article article,
        CancellationToken cancellationToken = default)
    {
        var isMaster = await db.Inventories.AsNoTracking()
            .Where(x => x.Id == article.InventoryId && x.CompanyId == article.CompanyId)
            .Select(x => (bool?)x.IsMaster)
            .SingleOrDefaultAsync(cancellationToken);
        if (!isMaster.HasValue)
            return null;

        if (isMaster.Value)
        {
            var masterReserved = await db.InventoryReservations.AsNoTracking()
                .Where(x => x.CompanyId == article.CompanyId && x.ArticleId == article.Id &&
                    x.Status == InventoryAPI.Models.Payments.InventoryReservationStatus.Active)
                .SumAsync(x => (decimal?)x.Quantity, cancellationToken) ?? 0m;
            return Math.Max(0m, article.Stock - masterReserved);
        }

        var warehouseId = await db.Warehouses.AsNoTracking()
            .Where(x => x.CompanyId == article.CompanyId && x.InventoryId == article.InventoryId &&
                x.IsDefault && x.IsActive)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (!warehouseId.HasValue)
            return null;

        var stock = await db.WarehouseStocks.AsNoTracking()
            .Where(x => x.CompanyId == article.CompanyId && x.WarehouseId == warehouseId.Value &&
                x.ArticleId == article.Id)
            .Select(x => (decimal?)x.Quantity)
            .SingleOrDefaultAsync(cancellationToken) ?? 0m;
        var reserved = await db.InventoryReservations.AsNoTracking()
            .Where(x => x.CompanyId == article.CompanyId && x.ArticleId == article.Id &&
                x.WarehouseId == warehouseId.Value &&
                x.Status == InventoryAPI.Models.Payments.InventoryReservationStatus.Active)
            .SumAsync(x => (decimal?)x.Quantity, cancellationToken) ?? 0m;

        return Math.Max(0m, stock - reserved);
    }

    public static async Task<StockDeltaResult> ApplyDeltaAsync(
        AppDbContext db,
        Article article,
        decimal delta,
        int? preferredWarehouseId = null,
        CancellationToken cancellationToken = default)
    {
        if (delta == 0m)
            return new StockDeltaResult(true, preferredWarehouseId, null);

        var isMaster = await db.Inventories.AsNoTracking()
            .Where(x => x.Id == article.InventoryId && x.CompanyId == article.CompanyId)
            .Select(x => (bool?)x.IsMaster)
            .SingleOrDefaultAsync(cancellationToken);
        if (!isMaster.HasValue)
            return new StockDeltaResult(false, null, "No se pudo validar el inventario del artículo.");

        if (article.Stock + delta < 0m)
            return new StockDeltaResult(false, preferredWarehouseId,
                "La operación dejaría el stock agregado del artículo en negativo.");

        if (isMaster.Value)
        {
            article.Stock += delta;
            article.ModificationDate = DateTime.UtcNow;
            return new StockDeltaResult(true, null, null);
        }

        var warehouses = db.Warehouses.AsNoTracking()
            .Where(x => x.CompanyId == article.CompanyId && x.InventoryId == article.InventoryId);
        var warehouseId = preferredWarehouseId.HasValue
            ? await warehouses.Where(x => x.Id == preferredWarehouseId.Value && x.IsActive)
                .Select(x => (int?)x.Id).SingleOrDefaultAsync(cancellationToken)
            : await warehouses.Where(x => x.IsDefault && x.IsActive)
                .Select(x => (int?)x.Id).SingleOrDefaultAsync(cancellationToken);

        if (!warehouseId.HasValue)
            return new StockDeltaResult(false, null,
                "El artículo no tiene un almacén válido. Configura un almacén predeterminado antes de registrar la operación.");

        var now = DateTime.UtcNow;
        if (!string.Equals(db.Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal))
        {
            var balance = await db.WarehouseStocks.SingleOrDefaultAsync(
                x => x.CompanyId == article.CompanyId &&
                    x.WarehouseId == warehouseId.Value && x.ArticleId == article.Id,
                cancellationToken);
            if (delta < 0m && (balance is null || balance.Quantity < -delta))
                return new StockDeltaResult(false, warehouseId,
                    $"El almacén no dispone de stock suficiente de «{article.Name}».");
            if (balance is null)
            {
                db.WarehouseStocks.Add(new WarehouseStock
                {
                    CompanyId = article.CompanyId,
                    WarehouseId = warehouseId.Value,
                    ArticleId = article.Id,
                    Quantity = delta,
                    UpdatedAtUtc = now
                });
            }
            else
            {
                balance.Quantity += delta;
                balance.UpdatedAtUtc = now;
            }

            article.Stock += delta;
            article.ModificationDate = now;
            return new StockDeltaResult(true, warehouseId, null);
        }

        await db.Database.ExecuteSqlRawAsync(
            "SET LOCAL omnistock.warehouse_stock_managed = 'on';", cancellationToken);
        if (delta < 0m)
        {
            var affected = await db.Database.ExecuteSqlInterpolatedAsync($$"""
                UPDATE "WarehouseStocks"
                SET "Quantity" = "Quantity" + {{delta}}, "UpdatedAtUtc" = {{now}}
                WHERE "CompanyId" = {{article.CompanyId}}
                  AND "WarehouseId" = {{warehouseId.Value}}
                  AND "ArticleId" = {{article.Id}}
                  AND "Quantity" >= {{-delta}};
                """, cancellationToken);
            if (affected != 1)
                return new StockDeltaResult(false, warehouseId,
                    $"El almacén no dispone de stock suficiente de «{article.Name}» para completar la venta.");
        }
        else
        {
            await db.Database.ExecuteSqlInterpolatedAsync($$"""
                INSERT INTO "WarehouseStocks"
                    ("CompanyId", "WarehouseId", "ArticleId", "Quantity", "UpdatedAtUtc")
                VALUES
                    ({{article.CompanyId}}, {{warehouseId.Value}}, {{article.Id}}, {{delta}}, {{now}})
                ON CONFLICT ("WarehouseId", "ArticleId")
                DO UPDATE SET
                    "Quantity" = "WarehouseStocks"."Quantity" + EXCLUDED."Quantity",
                    "UpdatedAtUtc" = EXCLUDED."UpdatedAtUtc";
                """, cancellationToken);
        }

        article.Stock += delta;
        article.ModificationDate = now;
        return new StockDeltaResult(true, warehouseId, null);
    }
}
