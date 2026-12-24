using InventoryAPI.Data;
using InventoryAPI.Models;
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
}
