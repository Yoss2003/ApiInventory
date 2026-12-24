using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.Payments;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

internal static class InventoryLotSaleAllocator
{
    internal sealed record LotSlice(InventoryLot Lot, decimal Quantity);
    internal sealed record AllocationResult(bool IsLotTracked, bool Success, string? Error, IReadOnlyList<LotSlice> Slices);

    public static async Task<AllocationResult> AllocateAsync(
        AppDbContext db, Article article, int? warehouseId, decimal quantity,
        CancellationToken cancellationToken = default)
    {
        if (!warehouseId.HasValue)
            return new AllocationResult(false, true, null, []);

        List<InventoryLot> lots;
        if (string.Equals(db.Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal))
        {
            lots = await db.InventoryLots.FromSqlInterpolated($"""
                SELECT * FROM "InventoryLots"
                WHERE "CompanyId" = {article.CompanyId}
                  AND "WarehouseId" = {warehouseId.Value}
                  AND "ArticleId" = {article.Id}
                ORDER BY CASE WHEN "ExpiresOn" IS NULL THEN 1 ELSE 0 END,
                         "ExpiresOn", "CreatedAtUtc", "Id"
                FOR UPDATE
                """).ToListAsync(cancellationToken);
        }
        else
        {
            lots = await db.InventoryLots
                .Where(x => x.CompanyId == article.CompanyId &&
                    x.WarehouseId == warehouseId.Value && x.ArticleId == article.Id)
                .ToListAsync(cancellationToken);
            lots = lots.OrderBy(x => x.ExpiresOn.HasValue ? 0 : 1)
                .ThenBy(x => x.ExpiresOn)
                .ThenBy(x => x.CreatedAtUtc)
                .ThenBy(x => x.Id).ToList();
        }

        if (lots.Count == 0)
            return new AllocationResult(false, true, null, []);

        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));
        var eligible = lots.Where(x => x.AvailableQuantity > 0m &&
            (!x.ExpiresOn.HasValue || x.ExpiresOn.Value >= today)).ToList();
        var reserved = await db.InventoryReservations.AsNoTracking()
            .Where(x => x.CompanyId == article.CompanyId && x.ArticleId == article.Id &&
                x.WarehouseId == warehouseId.Value && x.Status == InventoryReservationStatus.Active)
            .SumAsync(x => (decimal?)x.Quantity, cancellationToken) ?? 0m;

        var reservationRemaining = reserved;
        var slices = new List<LotSlice>();
        var quantityRemaining = quantity;
        foreach (var lot in eligible)
        {
            var reservedFromLot = Math.Min(lot.AvailableQuantity, reservationRemaining);
            reservationRemaining -= reservedFromLot;
            var sellable = lot.AvailableQuantity - reservedFromLot;
            if (sellable <= 0m) continue;

            var take = Math.Min(sellable, quantityRemaining);
            if (take <= 0m) continue;
            lot.AvailableQuantity -= take;
            slices.Add(new LotSlice(lot, take));
            quantityRemaining -= take;
            if (quantityRemaining == 0m) break;
        }

        if (quantityRemaining > 0m)
        {
            foreach (var slice in slices)
                slice.Lot.AvailableQuantity += slice.Quantity;
            return new AllocationResult(true, false,
                $"Los lotes vigentes de «{article.Name}» no cubren la cantidad solicitada después de respetar las reservas. Revisa vencimientos y existencias por lote.",
                []);
        }

        return new AllocationResult(true, true, null, slices);
    }

    public static IEnumerable<SaleDetailLotAllocation> CreateRecordsForDetails(
        int companyId, int saleId, IReadOnlyList<SaleDetail> details, IReadOnlyList<LotSlice> slices)
    {
        var sliceIndex = 0;
        var sliceRemaining = slices.Count > 0 ? slices[0].Quantity : 0m;
        foreach (var detail in details)
        {
            var detailRemaining = detail.Quantity;
            while (detailRemaining > 0m)
            {
                if (sliceIndex >= slices.Count)
                    throw new InvalidOperationException("La asignación de lotes no cubre la cantidad de los detalles de venta.");

                var slice = slices[sliceIndex];
                var take = Math.Min(detailRemaining, sliceRemaining);
                yield return new SaleDetailLotAllocation
                {
                    CompanyId = companyId,
                    SaleId = saleId,
                    SaleDetailId = detail.Id,
                    WarehouseId = slice.Lot.WarehouseId,
                    InventoryLotId = slice.Lot.Id,
                    LotCodeSnapshot = slice.Lot.LotCode,
                    ManufacturedOnSnapshot = slice.Lot.ManufacturedOn,
                    ExpiresOnSnapshot = slice.Lot.ExpiresOn,
                    Quantity = take
                };
                detailRemaining -= take;
                sliceRemaining -= take;
                if (sliceRemaining == 0m)
                {
                    sliceIndex++;
                    if (sliceIndex < slices.Count)
                        sliceRemaining = slices[sliceIndex].Quantity;
                }
            }
        }
        if (sliceIndex < slices.Count && sliceRemaining > 0m)
            throw new InvalidOperationException("La asignación de lotes excede la cantidad de los detalles de venta.");
    }
}
