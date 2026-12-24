using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InventoryAPI.Tests;

public sealed class InventoryLotSaleAllocatorTests
{
    [Fact]
    public async Task AllocateAsync_uses_FEFO_then_FIFO_and_skips_expired_lots()
    {
        await using var db = CreateDatabase();
        var article = Seed(db);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));
        db.InventoryLots.AddRange(
            Lot(1, "EXP-LATER", today.AddDays(20), DateTime.UtcNow.AddDays(-5), 4m),
            Lot(2, "EXP-SOONER-NEWER", today.AddDays(5), DateTime.UtcNow.AddDays(-1), 2m),
            Lot(3, "EXP-SOONER-OLDER", today.AddDays(5), DateTime.UtcNow.AddDays(-10), 3m),
            Lot(4, "EXPIRED", today.AddDays(-1), DateTime.UtcNow.AddDays(-20), 10m),
            Lot(5, "NO-EXPIRY", null, DateTime.UtcNow.AddDays(-30), 5m));
        await db.SaveChangesAsync();

        var result = await InventoryLotSaleAllocator.AllocateAsync(db, article, 800, 6m);

        Assert.True(result.Success);
        Assert.True(result.IsLotTracked);
        Assert.Equal(new[] { 3, 2, 1 }, result.Slices.Select(x => x.Lot.Id));
        Assert.Equal(new[] { 3m, 2m, 1m }, result.Slices.Select(x => x.Quantity));
        Assert.Equal(0m, (await db.InventoryLots.FindAsync(3))!.AvailableQuantity);
        Assert.Equal(0m, (await db.InventoryLots.FindAsync(2))!.AvailableQuantity);
        Assert.Equal(3m, (await db.InventoryLots.FindAsync(1))!.AvailableQuantity);
        Assert.Equal(10m, (await db.InventoryLots.FindAsync(4))!.AvailableQuantity);
    }

    [Fact]
    public async Task AllocateAsync_does_not_consume_reserved_quantity()
    {
        await using var db = CreateDatabase();
        var article = Seed(db);
        db.InventoryLots.AddRange(
            Lot(10, "LOT-A", DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5)).AddDays(2), DateTime.UtcNow, 5m),
            Lot(11, "LOT-B", DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5)).AddDays(3), DateTime.UtcNow.AddDays(1), 5m));
        db.InventoryReservations.Add(new InventoryAPI.Models.Payments.InventoryReservation
        {
            Id = 90, PaymentOrderId = 91, CompanyId = 1, ArticleId = 100, WarehouseId = 800,
            Quantity = 4m, Status = InventoryAPI.Models.Payments.InventoryReservationStatus.Active,
            CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5)
        });
        await db.SaveChangesAsync();

        var result = await InventoryLotSaleAllocator.AllocateAsync(db, article, 800, 7m);

        Assert.True(result.Success);
        Assert.Equal(new[] { 1m, 6m }, result.Slices.Select(x => x.Quantity));
        Assert.Equal(0m, (await db.InventoryLots.FindAsync(10))!.AvailableQuantity);
        Assert.Equal(4m, (await db.InventoryLots.FindAsync(11))!.AvailableQuantity);
    }

    [Fact]
    public async Task AllocateAsync_rejects_insufficient_valid_lots_without_mutating_any_lot()
    {
        await using var db = CreateDatabase();
        var article = Seed(db);
        db.InventoryLots.AddRange(
            Lot(20, "VALID", DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5)).AddDays(1), DateTime.UtcNow, 2m),
            Lot(21, "EXPIRED", DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5)).AddDays(-1), DateTime.UtcNow.AddDays(-1), 8m));
        await db.SaveChangesAsync();

        var result = await InventoryLotSaleAllocator.AllocateAsync(db, article, 800, 3m);

        Assert.False(result.Success);
        Assert.True(result.IsLotTracked);
        Assert.Equal(2m, (await db.InventoryLots.FindAsync(20))!.AvailableQuantity);
        Assert.Equal(8m, (await db.InventoryLots.FindAsync(21))!.AvailableQuantity);
    }

    [Fact]
    public async Task AllocateAsync_preserves_legacy_flow_when_no_lots_exist()
    {
        await using var db = CreateDatabase();
        var article = Seed(db);

        var result = await InventoryLotSaleAllocator.AllocateAsync(db, article, 800, 2m);

        Assert.True(result.Success);
        Assert.False(result.IsLotTracked);
        Assert.Empty(result.Slices);
    }

    private static AppDbContext CreateDatabase()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(options);
    }

    private static Article Seed(AppDbContext db)
    {
        db.Companies.Add(new Company { Id = 1, BusinessName = "Test", Ruc = "20100000001" });
        db.Inventories.Add(new Inventory
        {
            Id = 20, CompanyId = 1, UserId = 10, InventoryName = "Inventory",
            Username = "operator", CreationDate = DateTime.UtcNow, IsActive = true
        });
        var article = new Article
        {
            Id = 100, CompanyId = 1, InventoryId = 20, CategoryId = 1, BrandId = 1,
            Code = "LOT-ARTICLE", Name = "Artículo por lote", Model = "Modelo",
            Tracking = TrackingMode.Standard, Stock = 20m, MeasurementUnit = "Unidad",
            RegistrationDate = DateTime.UtcNow, ActionId = 1, IsActive = true
        };
        db.Articles.Add(article);
        db.Warehouses.Add(new Warehouse
        {
            Id = 800, CompanyId = 1, InventoryId = 20, Code = "MAIN", Name = "Principal",
            IsDefault = true, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
        });
        db.SaveChanges();
        return article;
    }

    private static InventoryLot Lot(int id, string code, DateOnly? expiry, DateTime created, decimal quantity) =>
        new()
        {
            Id = id, CompanyId = 1, WarehouseId = 800, ArticleId = 100, LotCode = code,
            ExpiresOn = expiry, ReceivedQuantity = quantity, AvailableQuantity = quantity, CreatedAtUtc = created
        };
}
