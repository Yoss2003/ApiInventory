using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InventoryAPI.Tests;

public sealed class WarehouseTransferLotTests
{
    [Fact]
    public async Task CreateAsync_persists_the_selected_source_lot_on_the_transfer_line()
    {
        await using var db = CreateDatabase();
        Seed(db);
        var service = new WarehouseTransferService(db, null!, new TestInventoryScope(db));

        var result = await service.CreateAsync(
            new WarehouseTransferCreateRequest(20, 800, 801, Guid.NewGuid(), null,
                [new WarehouseTransferLineRequest(100, 3m, 900)]),
            1, 10, false);

        Assert.Equal(ServiceStatus.Created, result.Status);
        var line = await db.WarehouseTransferLines.SingleAsync();
        Assert.Equal(100, line.ArticleId);
        Assert.Equal(900, line.InventoryLotId);
        Assert.Equal(3m, line.Quantity);
    }

    [Fact]
    public async Task CreateAsync_rejects_a_lot_from_another_source_warehouse()
    {
        await using var db = CreateDatabase();
        Seed(db);
        db.InventoryLots.Add(new InventoryLot
        {
            Id = 901, CompanyId = 1, WarehouseId = 801, ArticleId = 100,
            LotCode = "LOT-DEST", ReceivedQuantity = 5m, AvailableQuantity = 5m,
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        var service = new WarehouseTransferService(db, null!, new TestInventoryScope(db));

        var result = await service.CreateAsync(
            new WarehouseTransferCreateRequest(20, 800, 801, Guid.NewGuid(), null,
                [new WarehouseTransferLineRequest(100, 2m, 901)]),
            1, 10, false);

        Assert.Equal(ServiceStatus.BadRequest, result.Status);
        Assert.Empty(await db.WarehouseTransfers.ToListAsync());
        Assert.Empty(await db.WarehouseTransferLines.ToListAsync());
    }

    [Fact]
    public async Task CreateAsync_allows_multiple_distinct_lots_for_the_same_article()
    {
        await using var db = CreateDatabase();
        Seed(db);
        db.InventoryLots.Add(new InventoryLot
        {
            Id = 902, CompanyId = 1, WarehouseId = 800, ArticleId = 100,
            LotCode = "LOT-2", ReceivedQuantity = 4m, AvailableQuantity = 4m,
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        var service = new WarehouseTransferService(db, null!, new TestInventoryScope(db));

        var result = await service.CreateAsync(
            new WarehouseTransferCreateRequest(20, 800, 801, Guid.NewGuid(), null,
                [
                    new WarehouseTransferLineRequest(100, 2m, 900),
                    new WarehouseTransferLineRequest(100, 1m, 902)
                ]),
            1, 10, false);

        Assert.Equal(ServiceStatus.Created, result.Status);
        Assert.Equal(2, await db.WarehouseTransferLines.CountAsync());
        Assert.Equal(new[] { 900, 902 },
            await db.WarehouseTransferLines.OrderBy(x => x.InventoryLotId)
                .Select(x => x.InventoryLotId!.Value).ToArrayAsync());
    }

    private static AppDbContext CreateDatabase()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(options);
    }

    private static void Seed(AppDbContext db)
    {
        db.Companies.Add(new Company { Id = 1, BusinessName = "Test", Ruc = "20100000001" });
        db.Users.Add(new User { Id = 10, CompanyId = 1, Username = "operator", RoleId = 1, IsActive = true });
        db.Inventories.Add(new Inventory
        {
            Id = 20, CompanyId = 1, UserId = 10, InventoryName = "Test inventory",
            Username = "operator", CreationDate = DateTime.UtcNow, IsActive = true
        });
        db.Articles.Add(new Article
        {
            Id = 100, CompanyId = 1, InventoryId = 20, CategoryId = 1, BrandId = 1,
            Code = "ART-100", Name = "Artículo de prueba", Model = "Modelo",
            Tracking = TrackingMode.Standard, Stock = 10m, MeasurementUnit = "Unidad",
            RegistrationDate = DateTime.UtcNow, ActionId = 1, IsActive = true
        });
        db.Warehouses.AddRange(
            new Warehouse { Id = 800, CompanyId = 1, InventoryId = 20, Code = "SRC", Name = "Origen", IsDefault = true, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow },
            new Warehouse { Id = 801, CompanyId = 1, InventoryId = 20, Code = "DST", Name = "Destino", IsDefault = false, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow });
        db.InventoryLots.Add(new InventoryLot
        {
            Id = 900, CompanyId = 1, WarehouseId = 800, ArticleId = 100,
            LotCode = "LOT-1", ManufacturedOn = new DateOnly(2026, 1, 1),
            ExpiresOn = new DateOnly(2027, 1, 1), ReceivedQuantity = 5m,
            AvailableQuantity = 5m, CreatedAtUtc = DateTime.UtcNow
        });
        db.SaveChanges();
    }

    private sealed class TestInventoryScope(AppDbContext db) : IInventoryScopeService
    {
        public IQueryable<int> GetAccessibleInventoryIds(
            int companyId, int userId, bool isDeveloper, bool requireWrite = false, bool excludeMaster = true) =>
            db.Inventories.Where(x => x.CompanyId == companyId &&
                (isDeveloper || x.UserId == userId) &&
                (!excludeMaster || !x.IsMaster)).Select(x => x.Id);

        public Task<int?> GetActiveMasterInventoryIdAsync(int companyId, CancellationToken ct = default) =>
            Task.FromResult<int?>(null);
    }
}
