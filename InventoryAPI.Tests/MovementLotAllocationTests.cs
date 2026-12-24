using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class MovementLotAllocationTests
{
    [Fact]
    public void Movement_lot_metadata_is_request_only_and_allocation_is_persisted()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        using var db = new AppDbContext(options);
        var movementType = db.Model.FindEntityType(typeof(Movement));
        Assert.NotNull(movementType);
        Assert.Null(movementType.FindProperty(nameof(Movement.LotCode)));
        Assert.Null(movementType.FindProperty(nameof(Movement.ManufacturedOn)));
        Assert.Null(movementType.FindProperty(nameof(Movement.ExpiresOn)));

        var allocationType = db.Model.FindEntityType(typeof(MovementLotAllocation));
        Assert.NotNull(allocationType);
        Assert.Equal("MovementLotAllocations", allocationType.GetTableName());
        Assert.NotNull(allocationType.FindProperty(nameof(MovementLotAllocation.Effect)));
        Assert.NotNull(allocationType.FindProperty(nameof(MovementLotAllocation.Quantity)));
    }
    [Fact]
    public async Task First_lot_receipt_converts_existing_warehouse_balance_into_auditable_opening_lot()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new AppDbContext(options);
        db.WarehouseStocks.Add(new WarehouseStock
        {
            CompanyId = 1,
            WarehouseId = 80,
            ArticleId = 100,
            Quantity = 7m,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var now = DateTime.UtcNow;
        var openingLot = await InventoryLotOpeningBalance.EnsureAsync(db, 1, 80, 100, now);

        Assert.NotNull(openingLot);
        Assert.Equal("LEGACY-OPENING-80-100", openingLot.LotCode);
        Assert.Null(openingLot.ExpiresOn);
        Assert.Equal(7m, openingLot.ReceivedQuantity);
        Assert.Equal(7m, openingLot.AvailableQuantity);
        Assert.Equal(7m, (await db.WarehouseStocks.SingleAsync()).Quantity);

        var openingMovement = await db.Movements.SingleAsync();
        Assert.Equal(1, openingMovement.ActionId);
        Assert.Equal(7m, openingMovement.Amount);
        Assert.Contains("vencimiento y lote de origen desconocidos", openingMovement.Observation);
        Assert.Contains("Registro inicial del producto", openingMovement.Observation);

        var allocation = await db.MovementLotAllocations.SingleAsync();
        Assert.Equal(openingMovement.Id, allocation.MovementId);
        Assert.Equal(openingLot.Id, allocation.InventoryLotId);
        Assert.Equal("Receipt", allocation.Effect);
        Assert.Equal(7m, allocation.Quantity);

        var secondAttempt = await InventoryLotOpeningBalance.EnsureAsync(db, 1, 80, 100, now.AddMinutes(1));
        Assert.Null(secondAttempt);
        Assert.Single(await db.InventoryLots.ToListAsync());
        Assert.Single(await db.Movements.ToListAsync());
    }

}
