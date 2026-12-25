using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.Payments;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InventoryAPI.Tests;

public sealed class InventoryReservationServiceTests
{
    [Fact]
    public async Task CreateArticleAsync_assigns_initial_serialized_units_to_the_default_warehouse()
    {
        await using var db = CreateDatabase();
        db.Warehouses.Add(new Warehouse
        {
            Id = 800,
            CompanyId = 1,
            InventoryId = 20,
            Code = "MAIN",
            Name = "Almacén principal",
            IsDefault = true,
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        db.Actions.Add(new ActionItem { Id = 1, Name = "Entrada" });
        db.Categories.Add(new Category
        {
            Id = 1,
            InventoryId = 20,
            CompanyId = 1,
            Name = "Equipos",
            NameKey = "EQUIPOS",
            IsActive = true
        });
        db.Brands.Add(new Brand
        {
            Id = 1,
            InventoryId = 20,
            CategoryId = 1,
            CompanyId = 1,
            Name = "Marca de prueba",
            NameKey = "MARCA DE PRUEBA",
            IsActive = true
        });
        await db.SaveChangesAsync();

        var service = new ArticleService(
            new InventoryAPI.Repositories.WorkFlow(db),
            db,
            new TestPessimisticLocks(db),
            new TestInventoryScope(db),
            null!);

        var result = await service.CreateArticleAsync(new Article
        {
            InventoryId = 20,
            CategoryId = 1,
            BrandId = 1,
            Code = "SER-001",
            Name = "Equipo serializado",
            Tracking = TrackingMode.Serialized,
            ActionId = 1,
            Stock = 2m,
            MeasurementUnit = "Unidad",
            IsActive = true,
            Details =
            [
                new ArticleDetails { SerialNumber = "SERIAL-001" },
                new ArticleDetails { SerialNumber = "SERIAL-002" }
            ]
        }, companyId: 1, userId: 10, isDeveloper: false);

        Assert.Equal(ServiceStatus.Created, result.Status);
        var created = await db.Articles.Include(x => x.Details).SingleAsync();
        Assert.Equal(2m, created.Stock);
        Assert.Equal(2, created.Details.Count);
        Assert.All(created.Details, unit =>
        {
            Assert.Equal(800, unit.WarehouseId);
            Assert.True(unit.IsActive);
        });
        Assert.Equal(2m, (await db.WarehouseStocks.SingleAsync()).Quantity);
        var openingMovement = await db.Movements.SingleAsync();
        Assert.Equal(800, openingMovement.WarehouseId);
        Assert.Equal(2m, openingMovement.Amount);
    }

    [Fact]
    public async Task ReserveAsync_keeps_physical_stock_and_reduces_available_quantity()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db);

        var result = await service.ReserveAsync(
            300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));

        Assert.Equal(ServiceStatus.Created, result.Status);
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
        Assert.Equal(2m, await service.GetAvailableQuantityAsync(100, 1));
        var reservation = await db.InventoryReservations.SingleAsync();
        Assert.Equal(3m, reservation.Quantity);
        Assert.Equal(InventoryReservationStatus.Active, reservation.Status);
        Assert.Equal(PaymentOrderStatus.AwaitingPayment, (await db.PaymentOrders.SingleAsync()).Status);
    }

    [Fact]
    public async Task ReserveAsync_is_idempotent_for_the_same_order_and_expiration()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db);
        var expiresAt = DateTime.UtcNow.AddMinutes(10);

        var first = await service.ReserveAsync(300, 1, 10, false, expiresAt);
        var retry = await service.ReserveAsync(300, 1, 10, false, expiresAt.AddMinutes(1));

        Assert.Equal(ServiceStatus.Created, first.Status);
        Assert.Equal(ServiceStatus.Ok, retry.Status);
        Assert.Single(await db.InventoryReservations.ToListAsync());
        Assert.Equal(expiresAt, (await db.InventoryReservations.SingleAsync()).ExpiresAtUtc);
    }

    [Fact]
    public async Task ReserveAsync_uses_the_default_warehouse_and_keeps_the_reservation_when_default_changes()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db);
        var result = await service.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));
        var reservation = await db.InventoryReservations.SingleAsync();
        Assert.Equal(ServiceStatus.Created, result.Status);
        Assert.Equal(800, reservation.WarehouseId);
        var firstWarehouse = await db.Warehouses.SingleAsync(x => x.Id == 800);
        firstWarehouse.IsDefault = false;
        db.Warehouses.Add(new Warehouse { Id = 801, CompanyId = 1, InventoryId = 20, Code = "SECOND", Name = "Segundo almacén", IsDefault = true, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow });
        db.WarehouseStocks.Add(new WarehouseStock { CompanyId = 1, WarehouseId = 801, ArticleId = 100, Quantity = 20m, UpdatedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Assert.Equal(800, (await db.InventoryReservations.SingleAsync()).WarehouseId);
    }

    [Fact]
    public async Task ReserveAsync_rejects_when_only_expired_lots_cover_the_requested_quantity()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db, quantity: 3m, stock: 5m);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));
        db.InventoryLots.AddRange(
            new InventoryLot
            {
                CompanyId = 1, WarehouseId = 800, ArticleId = 100,
                LotCode = "VALID", ExpiresOn = today.AddDays(5),
                ReceivedQuantity = 2m, AvailableQuantity = 2m, CreatedAtUtc = DateTime.UtcNow
            },
            new InventoryLot
            {
                CompanyId = 1, WarehouseId = 800, ArticleId = 100,
                LotCode = "EXPIRED", ExpiresOn = today.AddDays(-1),
                ReceivedQuantity = 3m, AvailableQuantity = 3m, CreatedAtUtc = DateTime.UtcNow
            });
        await db.SaveChangesAsync();

        var result = await service.ReserveAsync(
            300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Empty(await db.InventoryReservations.ToListAsync());
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task ReserveAsync_uses_only_non_expired_lot_quantity_when_lots_exist()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db, quantity: 2m, stock: 5m);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));
        db.InventoryLots.AddRange(
            new InventoryLot
            {
                CompanyId = 1, WarehouseId = 800, ArticleId = 100,
                LotCode = "VALID", ExpiresOn = today.AddDays(5),
                ReceivedQuantity = 2m, AvailableQuantity = 2m, CreatedAtUtc = DateTime.UtcNow
            },
            new InventoryLot
            {
                CompanyId = 1, WarehouseId = 800, ArticleId = 100,
                LotCode = "EXPIRED", ExpiresOn = today.AddDays(-1),
                ReceivedQuantity = 3m, AvailableQuantity = 3m, CreatedAtUtc = DateTime.UtcNow
            });
        await db.SaveChangesAsync();

        var result = await service.ReserveAsync(
            300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));

        Assert.Equal(ServiceStatus.Created, result.Status);
        Assert.Equal(2m, (await db.InventoryReservations.SingleAsync()).Quantity);
        Assert.Equal(2m, (await db.InventoryLots.SingleAsync(x => x.LotCode == "VALID")).AvailableQuantity);
        Assert.Equal(3m, (await db.InventoryLots.SingleAsync(x => x.LotCode == "EXPIRED")).AvailableQuantity);
    }

    [Fact]
    public async Task ReserveAsync_rejects_when_default_warehouse_stock_is_insufficient_even_if_aggregate_stock_is_higher()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db);
        var warehouseStock = await db.WarehouseStocks.SingleAsync();
        warehouseStock.Quantity = 2m;
        await db.SaveChangesAsync();
        var result = await service.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));
        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Empty(await db.InventoryReservations.ToListAsync());
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task ReserveAsync_never_reserves_more_than_aggregate_stock_when_warehouse_balance_is_higher()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db, stock: 2m);
        var warehouseStock = await db.WarehouseStocks.SingleAsync();
        warehouseStock.Quantity = 5m;
        await db.SaveChangesAsync();

        var result = await service.ReserveAsync(
            300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Empty(await db.InventoryReservations.ToListAsync());
    }

    [Fact]
    public async Task ReserveAsync_rejects_a_quantity_greater_than_unreserved_stock()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db, quantity: 6m, stock: 5m);

        var result = await service.ReserveAsync(
            300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Empty(await db.InventoryReservations.ToListAsync());
        Assert.Equal(PaymentOrderStatus.Created, (await db.PaymentOrders.SingleAsync()).Status);
    }

    [Fact]
    public async Task ReserveAsync_reserves_the_selected_serialized_unit()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db, quantity: 1m, stock: 1m, serialized: true);
        db.Set<ArticleDetails>().Add(new ArticleDetails
        {
            Id = 700,
            ArticleId = 100,
            WarehouseId = 800,
            SerialNumber = "SER-700",
            IsActive = true,
            RegistrationDate = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var result = await service.ReserveAsync(
            300, 1, 10, false, DateTime.UtcNow.AddMinutes(10),
            [new SerializedReservationSelection(100, [700])]);

        Assert.Equal(ServiceStatus.Created, result.Status);
        var reservation = await db.InventoryReservations.SingleAsync();
        Assert.Equal(700, reservation.ArticleDetailId);
        Assert.Equal(1m, reservation.Quantity);
        Assert.Contains(700, await service.GetActiveReservedUnitIdsAsync(100, 1));
    }

    [Fact]
    public async Task ReserveAsync_rejects_a_serial_unit_from_a_different_warehouse()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db, quantity: 1m, stock: 1m, serialized: true);
        db.Warehouses.Add(new Warehouse
        {
            Id = 801, CompanyId = 1, InventoryId = 20, Code = "SECOND",
            Name = "Segundo almacén", IsDefault = false, IsActive = true,
            CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
        });
        db.WarehouseStocks.Add(new WarehouseStock
        {
            CompanyId = 1, WarehouseId = 801, ArticleId = 100,
            Quantity = 1m, UpdatedAtUtc = DateTime.UtcNow
        });
        db.Set<ArticleDetails>().Add(new ArticleDetails
        {
            Id = 799, ArticleId = 100, WarehouseId = 801,
            SerialNumber = "SER-799", IsActive = true, RegistrationDate = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var result = await service.ReserveAsync(
            300, 1, 10, false, DateTime.UtcNow.AddMinutes(10),
            [new SerializedReservationSelection(100, [799])]);

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Empty(await db.InventoryReservations.ToListAsync());
    }

    [Fact]
    public async Task Available_serialized_units_only_returns_units_from_the_default_warehouse()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db, quantity: 1m, stock: 2m, serialized: true);
        db.Warehouses.Add(new Warehouse
        {
            Id = 801, CompanyId = 1, InventoryId = 20, Code = "SECOND",
            Name = "Segundo almacén", IsDefault = false, IsActive = true,
            CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
        });
        db.WarehouseStocks.Add(new WarehouseStock
        {
            CompanyId = 1, WarehouseId = 801, ArticleId = 100,
            Quantity = 1m, UpdatedAtUtc = DateTime.UtcNow
        });
        db.Set<ArticleDetails>().AddRange(
            new ArticleDetails { Id = 700, ArticleId = 100, WarehouseId = 800, SerialNumber = "SER-700", IsActive = true, RegistrationDate = DateTime.UtcNow },
            new ArticleDetails { Id = 701, ArticleId = 100, WarehouseId = 801, SerialNumber = "SER-701", IsActive = true, RegistrationDate = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var serialUnits = new SerialUnitService(
            db, new TestPessimisticLocks(db), new TestInventoryScope(db), reservations);
        var result = await serialUnits.GetAvailableUnitsAsync(100, 1, 10, false);

        Assert.Equal(ServiceStatus.Ok, result.Status);
        var units = Assert.IsAssignableFrom<System.Collections.IEnumerable>(result.Payload);
        var ids = units.Cast<object>()
            .Select(unit => (int)unit.GetType().GetProperty("Id")!.GetValue(unit)!)
            .ToArray();
        Assert.Equal([700], ids);
    }

    [Fact]
    public async Task ReleaseAsync_does_not_release_while_a_payment_attempt_is_pending()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db);
        await service.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));
        AddAttempt(db, PaymentAttemptStatus.Pending);

        var result = await service.ReleaseAsync(300, 1, PaymentOrderStatus.Cancelled);

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Equal(InventoryReservationStatus.Active, (await db.InventoryReservations.SingleAsync()).Status);
        Assert.Equal(PaymentOrderStatus.AwaitingPayment, (await db.PaymentOrders.SingleAsync()).Status);
    }

    [Fact]
    public async Task ReleaseAsync_cancels_a_created_attempt_that_was_never_submitted()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db);
        await service.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));
        AddAttempt(db, PaymentAttemptStatus.Created);

        var result = await service.ReleaseAsync(300, 1, PaymentOrderStatus.Cancelled);

        Assert.Equal(ServiceStatus.Ok, result.Status);
        var attempt = await db.PaymentAttempts.SingleAsync();
        Assert.Equal(PaymentAttemptStatus.Cancelled, attempt.Status);
        Assert.NotNull(attempt.CompletedAtUtc);
        Assert.Equal(InventoryReservationStatus.Released, (await db.InventoryReservations.SingleAsync()).Status);
        Assert.Equal(PaymentOrderStatus.Cancelled, (await db.PaymentOrders.SingleAsync()).Status);
    }

    [Fact]
    public async Task ReleaseAsync_releases_after_a_definitive_rejection_and_is_idempotent()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db);
        await service.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));
        AddAttempt(db, PaymentAttemptStatus.Rejected);

        var first = await service.ReleaseAsync(300, 1, PaymentOrderStatus.Failed);
        var retry = await service.ReleaseAsync(300, 1, PaymentOrderStatus.Failed);

        Assert.Equal(ServiceStatus.Ok, first.Status);
        Assert.Equal(ServiceStatus.Ok, retry.Status);
        Assert.Equal(InventoryReservationStatus.Released, (await db.InventoryReservations.SingleAsync()).Status);
        Assert.Equal(5m, await service.GetAvailableQuantityAsync(100, 1));
    }

    [Fact]
    public async Task ConsumeAsync_requires_an_approved_attempt_and_consumes_only_active_reservations()
    {
        await using var db = CreateDatabase();
        var service = CreateService(db);
        await service.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));
        AddAttempt(db, PaymentAttemptStatus.Approved);

        var result = await service.ConsumeAsync(300, 1);

        Assert.Equal(ServiceStatus.Ok, result.Status);
        Assert.Equal(InventoryReservationStatus.Consumed, (await db.InventoryReservations.SingleAsync()).Status);
        Assert.Null((await db.PaymentOrders.SingleAsync()).SaleId);
    }

    [Fact]
    public async Task Available_serialized_units_exclude_units_reserved_by_pending_orders()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db, quantity: 1m, stock: 2m, serialized: true);
        db.Set<ArticleDetails>().AddRange(
            new ArticleDetails
            {
                Id = 700,
                ArticleId = 100,
                WarehouseId = 800,
                SerialNumber = "SER-700",
                IsActive = true,
                RegistrationDate = DateTime.UtcNow
            },
            new ArticleDetails
            {
                Id = 701,
                ArticleId = 100,
                WarehouseId = 800,
                SerialNumber = "SER-701",
                IsActive = true,
                RegistrationDate = DateTime.UtcNow
            });
        await db.SaveChangesAsync();

        var reserve = await reservations.ReserveAsync(
            300, 1, 10, false, DateTime.UtcNow.AddMinutes(10),
            [new SerializedReservationSelection(100, [700])]);
        Assert.Equal(ServiceStatus.Created, reserve.Status);

        var serialUnits = new SerialUnitService(
            db, new TestPessimisticLocks(db), new TestInventoryScope(db), reservations);
        var result = await serialUnits.GetAvailableUnitsAsync(100, 1, 10, false);

        Assert.Equal(ServiceStatus.Ok, result.Status);
        var units = Assert.IsAssignableFrom<System.Collections.IEnumerable>(result.Payload);
        var ids = units.Cast<object>()
            .Select(unit => (int)unit.GetType().GetProperty("Id")!.GetValue(unit)!)
            .ToArray();
        Assert.Equal([701], ids);
    }

    [Fact]
    public async Task Reserved_serial_unit_cannot_be_decommissioned()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db, quantity: 1m, stock: 1m, serialized: true);
        db.Set<ArticleDetails>().Add(new ArticleDetails
        {
            Id = 700,
            ArticleId = 100,
            WarehouseId = 800,
            SerialNumber = "SER-700",
            IsActive = true,
            RegistrationDate = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        await reservations.ReserveAsync(
            300, 1, 10, false, DateTime.UtcNow.AddMinutes(10),
            [new SerializedReservationSelection(100, [700])]);

        var serialUnits = new SerialUnitService(
            db, new TestPessimisticLocks(db), new TestInventoryScope(db), reservations);
        var result = await serialUnits.DecommissionUnitAsync(
            100,
            new DecommissionUnitRequest(700, "Unidad dañada"),
            1, 10, false, null, "operator");

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.True((await db.Set<ArticleDetails>().SingleAsync()).IsActive);
        Assert.Equal(1m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task Decommissioning_serial_unit_applies_one_warehouse_stock_delta_and_records_movement()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db, quantity: 1m, stock: 1m, serialized: true);
        db.Set<ArticleDetails>().Add(new ArticleDetails
        {
            Id = 700,
            ArticleId = 100,
            WarehouseId = 800,
            SerialNumber = "SER-700",
            IsActive = true,
            RegistrationDate = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var serialUnits = new SerialUnitService(
            db, new TestPessimisticLocks(db), new TestInventoryScope(db), reservations);
        var result = await serialUnits.DecommissionUnitAsync(
            100,
            new DecommissionUnitRequest(700, "Unidad dañada"),
            1, 10, false, null, "operator");

        Assert.Equal(ServiceStatus.Ok, result.Status);
        Assert.Equal(0m, (await db.Articles.SingleAsync()).Stock);
        var unit = await db.Set<ArticleDetails>().SingleAsync();
        Assert.False(unit.IsActive);
        Assert.Null(unit.WarehouseId);
        var movement = await db.Movements.SingleAsync();
        Assert.Equal(800, movement.WarehouseId);
        Assert.Equal(2, movement.ActionId);
        Assert.Equal(1m, movement.Amount);
    }

    [Fact]
    public async Task Reserved_serial_unit_cannot_be_edited_or_deleted()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db, quantity: 1m, stock: 1m, serialized: true);
        db.Set<ArticleDetails>().Add(new ArticleDetails
        {
            Id = 700,
            ArticleId = 100,
            WarehouseId = 800,
            SerialNumber = "SER-700",
            IsActive = true,
            RegistrationDate = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        await reservations.ReserveAsync(
            300, 1, 10, false, DateTime.UtcNow.AddMinutes(10),
            [new SerializedReservationSelection(100, [700])]);

        var articles = new ArticleService(
            new InventoryAPI.Repositories.WorkFlow(db),
            db,
            new TestPessimisticLocks(db),
            new TestInventoryScope(db),
            reservations);

        var updated = await articles.UpdateDetailAsync(new ArticleDetails
        {
            Id = 700, ArticleId = 100, SerialNumber = "SER-700-UPDATED"
        });
        var deleted = await articles.DeleteDetailAsync(700);

        Assert.False(updated);
        Assert.False(deleted);
        Assert.Equal("SER-700", (await db.Set<ArticleDetails>().SingleAsync()).SerialNumber);
        Assert.True((await db.Set<ArticleDetails>().SingleAsync()).IsActive);
        Assert.Equal(1m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task QuickSale_does_not_consume_stock_reserved_for_a_pending_payment()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        await reservations.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));

        var sales = new SaleService(
            new InventoryAPI.Repositories.WorkFlow(db),
            db,
            new TestPessimisticLocks(db),
            new TestInventoryScope(db),
            reservations);

        var result = await sales.QuickSaleAsync(
            new QuickSaleRequest(100, 3m, 10m, null, "Efectivo", null, Guid.NewGuid(), null),
            1, 10, false);

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Empty(await db.Sales.ToListAsync());
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task Authorized_sale_path_does_not_consume_stock_reserved_for_a_pending_payment()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        await reservations.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));
        db.SalesModes.Add(new SalesMode { Id = 1, SalesModeName = "Venta mostrador" });
        await db.SaveChangesAsync();

        var sales = new SaleService(
            new InventoryAPI.Repositories.WorkFlow(db),
            db,
            new TestPessimisticLocks(db),
            new TestInventoryScope(db),
            reservations);

        var result = await sales.ProcessSaleAsync(new Sale
        {
            CompanyId = 1,
            UserId = 10,
            SalesModeId = 1,
            PaymentType = PaymentType.Efectivo,
            AmountReceived = 30m,
            ChangeGiven = 0m,
            SaleDetails = [new SaleDetail { ArticleId = 100, Quantity = 3m, UnitPrice = 10m }]
        });

        Assert.False(result.Success);
        Assert.Contains("reservadas", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await db.Sales.ToListAsync());
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task Assignment_does_not_consume_stock_reserved_for_a_pending_payment()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        await reservations.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));

        var assignments = new AssignmentService(
            db, null!, null!, new TestPessimisticLocks(db),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AssignmentService>.Instance,
            reservations);

        var result = await assignments.AssignAsync(
            new AssignRequest(100, 3m, "Responsable", null, null, Guid.NewGuid(), null),
            1, 10, false);

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Empty(await db.ArticleAssignments.ToListAsync());
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task Assignment_success_updates_the_selected_warehouse_and_aggregate_stock()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        var assignments = new AssignmentService(
            db, null!, null!, new TestPessimisticLocks(db),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AssignmentService>.Instance,
            reservations);

        var result = await assignments.AssignAsync(
            new AssignRequest(100, 2m, "Responsable", null, null, Guid.NewGuid(), null),
            1, 10, false);

        Assert.Equal(ServiceStatus.Created, result.Status);
        Assert.Equal(3m, (await db.Articles.SingleAsync()).Stock);
        Assert.Equal(3m, (await db.WarehouseStocks.SingleAsync()).Quantity);
        var movement = await db.Movements.SingleAsync();
        Assert.Equal(800, movement.WarehouseId);
        Assert.Equal(3, movement.ActionId);
        Assert.Equal(2m, movement.Amount);
    }

    [Fact]
    public async Task Assignment_return_restores_the_original_warehouse_and_aggregate_stock()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        var assignments = new AssignmentService(
            db, null!, null!, new TestPessimisticLocks(db),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AssignmentService>.Instance,
            reservations);

        var assigned = await assignments.AssignAsync(
            new AssignRequest(100, 2m, "Responsable", null, null, Guid.NewGuid(), null),
            1, 10, false);
        var created = Assert.IsType<CreatedAssignmentResponse>(assigned.Payload);

        var returned = await assignments.ReturnAsync(
            created.Id,
            new ReturnRequest(1m, "Devolución parcial", Guid.NewGuid(), null),
            1, 10, false);

        Assert.Equal(ServiceStatus.Ok, returned.Status);
        Assert.Equal(4m, (await db.Articles.SingleAsync()).Stock);
        Assert.Equal(4m, (await db.WarehouseStocks.SingleAsync()).Quantity);
        Assert.Equal(1m, (await db.ArticleAssignments.SingleAsync()).ReturnedQuantity);
        var returnMovement = await db.Movements.OrderBy(x => x.Id).LastAsync();
        Assert.Equal(800, returnMovement.WarehouseId);
        Assert.Equal(1, returnMovement.ActionId);
        Assert.Equal(1m, returnMovement.Amount);
    }

    [Fact]
    public async Task Manual_stock_exit_does_not_consume_stock_reserved_for_a_pending_payment()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        await reservations.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));

        var movements = new MovementService(
            new InventoryAPI.Repositories.WorkFlow(db),
            db,
            new TestPessimisticLocks(db),
            new TestInventoryScope(db),
            reservations);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            movements.CreateAsync(new Movement
            {
                ArticleId = 100,
                CompanyId = 1,
                ActionId = 2,
                Amount = 3m
            }));

        Assert.Contains("reservado", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await db.Movements.ToListAsync());
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task Manual_stock_issue_updates_the_default_warehouse_and_aggregate_stock()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        var movements = new MovementService(
            new InventoryAPI.Repositories.WorkFlow(db), db,
            new TestPessimisticLocks(db), new TestInventoryScope(db), reservations);

        var created = await movements.CreateAsync(new Movement
        {
            ArticleId = 100,
            CompanyId = 1,
            ActionId = 2,
            Amount = 2m,
            Observation = "Salida manual"
        });

        Assert.True(created);
        Assert.Equal(3m, (await db.Articles.SingleAsync()).Stock);
        Assert.Equal(3m, (await db.WarehouseStocks.SingleAsync()).Quantity);
        var movement = await db.Movements.SingleAsync();
        Assert.Equal(800, movement.WarehouseId);
        Assert.Equal(2m, movement.Amount);
    }

    [Fact]
    public async Task Master_inventory_movements_use_aggregate_stock_without_a_physical_warehouse()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        var inventory = await db.Inventories.SingleAsync();
        inventory.IsMaster = true;
        db.WarehouseStocks.RemoveRange(await db.WarehouseStocks.ToListAsync());
        db.Warehouses.RemoveRange(await db.Warehouses.ToListAsync());
        await db.SaveChangesAsync();

        var movements = new MovementService(
            new InventoryAPI.Repositories.WorkFlow(db),
            db,
            new TestPessimisticLocks(db),
            new TestInventoryScope(db),
            reservations);

        var movement = new Movement
        {
            ArticleId = 100,
            CompanyId = 1,
            ActionId = 1,
            Amount = 2m,
            Observation = "Entrada al inventario maestro"
        };

        Assert.True(await movements.CreateAsync(movement));
        Assert.Null(movement.WarehouseId);
        Assert.Equal(7m, (await db.Articles.SingleAsync()).Stock);

        var reversal = await movements.CancelStockMovementAsync(
            movement.Id, 1, 10, "Revertir entrada de inventario maestro");

        Assert.True(reversal.Success);
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
        var reversalMovement = await db.Movements.SingleAsync(x => x.Id != movement.Id);
        Assert.Null(reversalMovement.WarehouseId);
        Assert.Single(await db.MovementCancellations.ToListAsync());
    }

    [Fact]
    public async Task Reversing_a_manual_entry_restores_the_default_warehouse_and_aggregate_stock()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        var movements = new MovementService(
            new InventoryAPI.Repositories.WorkFlow(db), db,
            new TestPessimisticLocks(db), new TestInventoryScope(db), reservations);
        var created = await movements.CreateAsync(new Movement
        {
            ArticleId = 100, CompanyId = 1, ActionId = 1,
            Amount = 2m, Observation = "Entrada manual"
        });
        Assert.True(created);
        Assert.Equal(7m, (await db.WarehouseStocks.SingleAsync()).Quantity);

        var reversal = await movements.CancelStockMovementAsync(
            (await db.Movements.OrderBy(x => x.Id).FirstAsync()).Id,
            1, 10, "Revertir entrada manual");

        Assert.True(reversal.Success, reversal.Error);
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
        Assert.Equal(5m, (await db.WarehouseStocks.SingleAsync()).Quantity);
        var reversedMovement = await db.Movements.OrderBy(x => x.Id).LastAsync();
        Assert.Equal(800, reversedMovement.WarehouseId);
        Assert.Equal(2, reversedMovement.ActionId);
        Assert.Equal(2m, reversedMovement.Amount);
    }

    [Fact]
    public async Task Reversing_an_entry_cannot_reduce_stock_committed_to_pending_payments()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        await reservations.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));
        db.Movements.Add(new Movement
        {
            Id = 900,
            ArticleId = 100,
            CompanyId = 1,
            ActionId = 1,
            Amount = 3m,
            MovementDate = DateTime.UtcNow,
            Observation = "Entrada manual"
        });
        await db.SaveChangesAsync();

        var movements = new MovementService(
            new InventoryAPI.Repositories.WorkFlow(db),
            db,
            new TestPessimisticLocks(db),
            new TestInventoryScope(db),
            reservations);

        var result = await movements.CancelStockMovementAsync(900, 1, 10, "Corregir entrada");

        Assert.False(result.Success);
        Assert.Contains("reservadas", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await db.MovementCancellations.ToListAsync());
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task Deleting_an_unassigned_serial_unit_updates_its_warehouse_and_records_an_issue()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db, quantity: 1m, stock: 1m, serialized: true);
        db.Set<ArticleDetails>().Add(new ArticleDetails
        {
            Id = 700, ArticleId = 100, WarehouseId = 800,
            SerialNumber = "SER-700", IsActive = true,
            RegistrationDate = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var articles = new ArticleService(
            new InventoryAPI.Repositories.WorkFlow(db), db,
            new TestPessimisticLocks(db), new TestInventoryScope(db), reservations);
        var result = await articles.DeleteDetailAuthorizedAsync(700, 1, 10, false);

        Assert.Equal(ServiceStatus.NoContent, result.Status);
        Assert.Equal(0m, (await db.Articles.SingleAsync()).Stock);
        Assert.Equal(0m, (await db.WarehouseStocks.SingleAsync()).Quantity);
        var detail = await db.Set<ArticleDetails>().SingleAsync();
        Assert.False(detail.IsActive);
        Assert.Null(detail.WarehouseId);
        var movement = await db.Movements.SingleAsync();
        Assert.Equal(800, movement.WarehouseId);
        Assert.Equal(2, movement.ActionId);
        Assert.Equal(1m, movement.Amount);
    }

    [Fact]
    public async Task Article_stock_adjustment_cannot_reduce_below_active_reservations()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        await reservations.ReserveAsync(300, 1, 10, false, DateTime.UtcNow.AddMinutes(10));
        db.Categories.Add(new Category
        {
            Id = 1,
            InventoryId = 20,
            CompanyId = 1,
            Name = "General",
            NameKey = "GENERAL",
            IsActive = true
        });
        await db.SaveChangesAsync();

        var articles = new ArticleService(
            new InventoryAPI.Repositories.WorkFlow(db),
            db,
            new TestPessimisticLocks(db),
            new TestInventoryScope(db),
            reservations);

        var result = await articles.UpdateArticleAsync(100, new Article
        {
            Id = 100,
            CompanyId = 1,
            InventoryId = 20,
            CategoryId = 1,
            BrandId = null,
            Code = "ART-100",
            Name = "Test article",
            Model = "Model",
            Tracking = TrackingMode.Standard,
            Stock = 2m,
            MeasurementUnit = "Unidad",
            ActionId = 1,
            IsActive = true
        }, 1, 10, false);

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task Article_stock_adjustment_updates_warehouse_and_aggregate_through_managed_writer()
    {
        await using var db = CreateDatabase();
        var reservations = CreateService(db);
        db.Categories.Add(new Category
        {
            Id = 1, InventoryId = 20, CompanyId = 1,
            Name = "General", NameKey = "GENERAL", IsActive = true
        });
        db.Brands.Add(new Brand
        {
            Id = 1, InventoryId = 20, CategoryId = 1, CompanyId = 1,
            Name = "Marca de prueba", NameKey = "MARCA DE PRUEBA", IsActive = true
        });
        await db.SaveChangesAsync();

        var articles = new ArticleService(
            new InventoryAPI.Repositories.WorkFlow(db), db,
            new TestPessimisticLocks(db), new TestInventoryScope(db), reservations);
        var result = await articles.UpdateArticleAsync(100, new Article
        {
            Id = 100, CompanyId = 1, InventoryId = 20, CategoryId = 1, BrandId = 1,
            Code = "ART-100", Name = "Test article", Model = "Model",
            Tracking = TrackingMode.Standard, Stock = 7m,
            MeasurementUnit = "Unidad", ActionId = 1, IsActive = true
        }, 1, 10, false);

        Assert.Equal(ServiceStatus.NoContent, result.Status);
        Assert.Equal(7m, (await db.Articles.SingleAsync()).Stock);
        Assert.Equal(7m, (await db.WarehouseStocks.SingleAsync()).Quantity);
        var movement = await db.Movements.SingleAsync();
        Assert.Equal(2m, movement.Amount);
        Assert.Equal(800, movement.WarehouseId);
    }

    [Fact]
    public async Task Article_stock_adjustment_cannot_use_stock_from_another_warehouse()
    {
        await using var db = CreateDatabase();
        db.Categories.Add(new Category
        {
            Id = 1, InventoryId = 20, CompanyId = 1,
            Name = "General", NameKey = "GENERAL", IsActive = true
        });
        db.Brands.Add(new Brand
        {
            Id = 1, InventoryId = 20, CategoryId = 1, CompanyId = 1,
            Name = "Marca de prueba", NameKey = "MARCA DE PRUEBA", IsActive = true
        });
        db.Articles.Add(new Article
        {
            Id = 100, CompanyId = 1, InventoryId = 20, CategoryId = 1, BrandId = 1,
            Code = "ART-100", Name = "Test article", Model = "Model",
            Tracking = TrackingMode.Standard, Stock = 10m,
            MeasurementUnit = "Unidad", RegistrationDate = DateTime.UtcNow,
            ActionId = 1, IsActive = true
        });
        db.Warehouses.AddRange(
            new Warehouse { Id = 800, CompanyId = 1, InventoryId = 20, Code = "MAIN", Name = "Principal", IsDefault = true, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow },
            new Warehouse { Id = 801, CompanyId = 1, InventoryId = 20, Code = "AUX", Name = "Auxiliar", IsDefault = false, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow });
        db.WarehouseStocks.AddRange(
            new WarehouseStock { CompanyId = 1, WarehouseId = 800, ArticleId = 100, Quantity = 2m, UpdatedAtUtc = DateTime.UtcNow },
            new WarehouseStock { CompanyId = 1, WarehouseId = 801, ArticleId = 100, Quantity = 8m, UpdatedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var reservations = new InventoryReservationService(db, new TestPessimisticLocks(db), new TestInventoryScope(db));
        var articles = new ArticleService(
            new InventoryAPI.Repositories.WorkFlow(db), db,
            new TestPessimisticLocks(db), new TestInventoryScope(db), reservations);

        var result = await articles.UpdateArticleAsync(100, new Article
        {
            Id = 100, CompanyId = 1, InventoryId = 20, CategoryId = 1, BrandId = 1,
            Code = "ART-100", Name = "Test article", Model = "Model",
            Tracking = TrackingMode.Standard, Stock = 5m,
            MeasurementUnit = "Unidad", ActionId = 1, IsActive = true
        }, 1, 10, false);

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Equal(10m, (await db.Articles.SingleAsync()).Stock);
        Assert.Empty(await db.Movements.ToListAsync());
    }

    [Fact]
    public async Task Article_stock_reduction_consumes_FEFO_lots_and_records_issue_allocations()
    {
        await using var db = CreateDatabase();
        db.Categories.Add(new Category
        {
            Id = 1, InventoryId = 20, CompanyId = 1,
            Name = "General", NameKey = "GENERAL", IsActive = true
        });
        db.Brands.Add(new Brand
        {
            Id = 1, InventoryId = 20, CategoryId = 1, CompanyId = 1,
            Name = "Marca de prueba", NameKey = "MARCA DE PRUEBA", IsActive = true
        });
        db.Articles.Add(new Article
        {
            Id = 100, CompanyId = 1, InventoryId = 20, CategoryId = 1, BrandId = 1,
            Code = "ART-100", Name = "Test article", Model = "Model",
            Tracking = TrackingMode.Standard, Stock = 5m,
            MeasurementUnit = "Unidad", RegistrationDate = DateTime.UtcNow,
            ActionId = 1, IsActive = true
        });
        db.Warehouses.Add(new Warehouse
        {
            Id = 800, CompanyId = 1, InventoryId = 20, Code = "MAIN",
            Name = "Principal", IsDefault = true, IsActive = true,
            CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
        });
        db.WarehouseStocks.Add(new WarehouseStock
        {
            CompanyId = 1, WarehouseId = 800, ArticleId = 100,
            Quantity = 5m, UpdatedAtUtc = DateTime.UtcNow
        });
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));
        db.InventoryLots.AddRange(
            new InventoryLot
            {
                Id = 901, CompanyId = 1, WarehouseId = 800, ArticleId = 100,
                LotCode = "FEFO-1", ExpiresOn = today.AddDays(1),
                ReceivedQuantity = 2m, AvailableQuantity = 2m, CreatedAtUtc = DateTime.UtcNow.AddDays(-2)
            },
            new InventoryLot
            {
                Id = 902, CompanyId = 1, WarehouseId = 800, ArticleId = 100,
                LotCode = "FEFO-2", ExpiresOn = today.AddDays(2),
                ReceivedQuantity = 3m, AvailableQuantity = 3m, CreatedAtUtc = DateTime.UtcNow.AddDays(-1)
            });
        await db.SaveChangesAsync();

        var reservations = new InventoryReservationService(db, new TestPessimisticLocks(db), new TestInventoryScope(db));
        var articles = new ArticleService(
            new InventoryAPI.Repositories.WorkFlow(db), db,
            new TestPessimisticLocks(db), new TestInventoryScope(db), reservations);

        var result = await articles.UpdateArticleAsync(100, new Article
        {
            Id = 100, CompanyId = 1, InventoryId = 20, CategoryId = 1, BrandId = 1,
            Code = "ART-100", Name = "Test article", Model = "Model",
            Tracking = TrackingMode.Standard, Stock = 2m,
            MeasurementUnit = "Unidad", ActionId = 1, IsActive = true
        }, 1, 10, false);

        Assert.Equal(ServiceStatus.NoContent, result.Status);
        Assert.Equal(0m, (await db.InventoryLots.SingleAsync(x => x.Id == 901)).AvailableQuantity);
        Assert.Equal(2m, (await db.InventoryLots.SingleAsync(x => x.Id == 902)).AvailableQuantity);
        var movement = await db.Movements.SingleAsync();
        var allocations = await db.MovementLotAllocations.OrderBy(x => x.InventoryLotId).ToListAsync();
        Assert.Equal(2, allocations.Count);
        Assert.All(allocations, x => Assert.Equal("Issue", x.Effect));
        Assert.Equal(new[] { 2m, 1m }, allocations.Select(x => x.Quantity));
        Assert.All(allocations, x => Assert.Equal(movement.Id, x.MovementId));
    }

    [Fact]
    public async Task Article_stock_increase_adds_a_traceable_receipt_lot_when_lot_tracking_is_active()
    {
        await using var db = CreateDatabase();
        db.Categories.Add(new Category
        {
            Id = 1, InventoryId = 20, CompanyId = 1,
            Name = "General", NameKey = "GENERAL", IsActive = true
        });
        db.Brands.Add(new Brand
        {
            Id = 1, InventoryId = 20, CategoryId = 1, CompanyId = 1,
            Name = "Marca de prueba", NameKey = "MARCA DE PRUEBA", IsActive = true
        });
        db.Articles.Add(new Article
        {
            Id = 100, CompanyId = 1, InventoryId = 20, CategoryId = 1, BrandId = 1,
            Code = "ART-100", Name = "Test article", Model = "Model",
            Tracking = TrackingMode.Standard, Stock = 5m,
            MeasurementUnit = "Unidad", RegistrationDate = DateTime.UtcNow,
            ActionId = 1, IsActive = true
        });
        db.Warehouses.Add(new Warehouse
        {
            Id = 800, CompanyId = 1, InventoryId = 20, Code = "MAIN",
            Name = "Principal", IsDefault = true, IsActive = true,
            CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
        });
        db.WarehouseStocks.Add(new WarehouseStock
        {
            CompanyId = 1, WarehouseId = 800, ArticleId = 100,
            Quantity = 5m, UpdatedAtUtc = DateTime.UtcNow
        });
        db.InventoryLots.Add(new InventoryLot
        {
            Id = 903, CompanyId = 1, WarehouseId = 800, ArticleId = 100,
            LotCode = "EXISTING", ReceivedQuantity = 5m, AvailableQuantity = 5m,
            CreatedAtUtc = DateTime.UtcNow.AddDays(-1)
        });
        await db.SaveChangesAsync();

        var reservations = new InventoryReservationService(db, new TestPessimisticLocks(db), new TestInventoryScope(db));
        var articles = new ArticleService(
            new InventoryAPI.Repositories.WorkFlow(db), db,
            new TestPessimisticLocks(db), new TestInventoryScope(db), reservations);

        var result = await articles.UpdateArticleAsync(100, new Article
        {
            Id = 100, CompanyId = 1, InventoryId = 20, CategoryId = 1, BrandId = 1,
            Code = "ART-100", Name = "Test article", Model = "Model",
            Tracking = TrackingMode.Standard, Stock = 7m,
            MeasurementUnit = "Unidad", ActionId = 1, IsActive = true
        }, 1, 10, false);

        Assert.Equal(ServiceStatus.NoContent, result.Status);
        var movement = await db.Movements.SingleAsync();
        var adjustmentLot = await db.InventoryLots.SingleAsync(x => x.Id != 903);
        Assert.Equal($"ADJ-{movement.Id}", adjustmentLot.LotCode);
        Assert.Equal(2m, adjustmentLot.ReceivedQuantity);
        Assert.Equal(2m, adjustmentLot.AvailableQuantity);
        var allocation = await db.MovementLotAllocations.SingleAsync();
        Assert.Equal(movement.Id, allocation.MovementId);
        Assert.Equal(adjustmentLot.Id, allocation.InventoryLotId);
        Assert.Equal("Receipt", allocation.Effect);
        Assert.Equal(2m, allocation.Quantity);
    }

    private static AppDbContext CreateDatabase()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var db = new AppDbContext(options);
        db.Companies.Add(new Company { Id = 1, BusinessName = "Test", Ruc = "20100000001" });
        db.Users.Add(new User { Id = 10, CompanyId = 1, Username = "operator", RoleId = 1, IsActive = true });
        db.Inventories.Add(new Inventory
        {
            Id = 20,
            CompanyId = 1,
            UserId = 10,
            InventoryName = "Operator inventory",
            Username = "operator",
            CreationDate = DateTime.UtcNow,
            IsActive = true
        });
        return db;
    }

    private static InventoryReservationService CreateService(
        AppDbContext db,
        decimal quantity = 3m,
        decimal stock = 5m,
        bool serialized = false)
    {
        if (!db.PaymentOrders.Any())
        {
            db.Articles.Add(new Article
            {
                Id = 100,
                CompanyId = 1,
                InventoryId = 20,
                CategoryId = 1,
                BrandId = 1,
                Code = "ART-100",
                Name = "Test article",
                Model = "Model",
                Tracking = serialized ? TrackingMode.Serialized : TrackingMode.Standard,
                Stock = stock,
                MeasurementUnit = "Unidad",
                RegistrationDate = DateTime.UtcNow,
                ActionId = 1,
                IsActive = true
            });
            db.PaymentOrders.Add(new PaymentOrder
            {
                Id = 300,
                CompanyId = 1,
                CreatedByUserId = 10,
                IdempotencyKey = Guid.NewGuid(),
                Amount = 30m,
                Currency = "PEN",
                Status = PaymentOrderStatus.Created,
                SaleSnapshotJson = "{}"
            });
            db.CompanyPaymentAccounts.Add(new CompanyPaymentAccount
            {
                Id = 500,
                CompanyId = 1,
                ProviderCode = PaymentProviderCodes.Izipay,
                Environment = PaymentProviderEnvironment.Sandbox,
                MerchantCode = "TEST-MERCHANT",
                ProtectedCredentials = "test-only",
                Status = CompanyPaymentAccountStatus.PendingSetup
            });
            db.PaymentOrderItems.Add(new PaymentOrderItem
            {
                Id = 400,
                PaymentOrderId = 300,
                CompanyId = 1,
                ArticleId = 100,
                Quantity = quantity,
                UnitPrice = 10m,
                LineTotal = quantity * 10m,
                TrackingModeSnapshot = serialized ? nameof(TrackingMode.Serialized) : nameof(TrackingMode.Standard)
            });
            db.SaveChanges();
        }

        if (!db.Warehouses.Any())
        {
            db.Warehouses.Add(new Warehouse { Id = 800, CompanyId = 1, InventoryId = 20, Code = "MAIN", Name = "Almacén principal", IsDefault = true, IsActive = true, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow });
            db.SaveChanges();
            db.WarehouseStocks.Add(new WarehouseStock { CompanyId = 1, WarehouseId = 800, ArticleId = 100, Quantity = stock, UpdatedAtUtc = DateTime.UtcNow });
            db.SaveChanges();
        }
        var scope = new TestInventoryScope(db);
        return new InventoryReservationService(db, new TestPessimisticLocks(db), scope);
    }

    private static void AddAttempt(AppDbContext db, string status)
    {
        db.PaymentAttempts.Add(new PaymentAttempt
        {
            PaymentOrderId = 300,
            CompanyId = 1,
            CompanyPaymentAccountId = 500,
            ProviderCode = PaymentProviderCodes.Izipay,
            AttemptNumber = 1,
            IdempotencyKey = Guid.NewGuid(),
            Status = status,
            Amount = 30m,
            Currency = "PEN"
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

    private sealed class TestPessimisticLocks(AppDbContext db) : IPessimisticLockRepository
    {
        public Task<Article?> LockArticleAsync(int articleId, int companyId) =>
            db.Articles.SingleOrDefaultAsync(x => x.Id == articleId && x.CompanyId == companyId);

        public Task<PaymentOrder?> LockPaymentOrderAsync(int paymentOrderId, int companyId) =>
            db.PaymentOrders.SingleOrDefaultAsync(x => x.Id == paymentOrderId && x.CompanyId == companyId);

        public Task<Sale?> LockSaleAsync(int saleId, int companyId) => Task.FromResult<Sale?>(null);
        public Task<SaleInstallment?> LockSaleInstallmentAsync(int installmentId, int saleId, int companyId) =>
            Task.FromResult<SaleInstallment?>(null);
        public Task<AccountReceivable?> LockAccountReceivableAsync(int installmentId, int companyId) =>
            Task.FromResult<AccountReceivable?>(null);
        public Task<Movement?> LockMovementAsync(int movementId, int companyId) =>
            db.Movements.SingleOrDefaultAsync(x => x.Id == movementId && x.CompanyId == companyId);
        public Task<ArticleAssignment?> LockAssignmentAsync(int assignmentId, int companyId) =>
            db.ArticleAssignments.SingleOrDefaultAsync(x => x.Id == assignmentId && x.CompanyId == companyId);
        public Task<PasswordRecoveryRequest?> LockPasswordRecoveryByHashAsync(string tokenHash) =>
            Task.FromResult<PasswordRecoveryRequest?>(null);
        public Task<InventoryAPI.Models.RefreshSession?> LockRefreshSessionByHashAsync(string tokenHash) => Task.FromResult<InventoryAPI.Models.RefreshSession?>(null);
        public Task AcquirePasswordRecoveryUserLockAsync(int userId) => Task.CompletedTask;
        public Task<User?> LockUserAsync(int userId) => Task.FromResult<User?>(null);
        public Task AcquireCompanyAdvisoryLockAsync(int lockNamespace, int companyId) => Task.CompletedTask;
    }
}
