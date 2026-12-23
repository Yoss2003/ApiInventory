using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.Payments;
using InventoryAPI.Repositories;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InventoryAPI.Tests;

public sealed class PaymentOrderCheckoutTests
{
    [Fact]
    public async Task CreateQrOrder_reserves_inventory_without_creating_a_sale_or_movement()
    {
        await using var db = await CreateDatabaseAsync();
        var sales = CreateSaleService(db);
        var request = CreateRequest();

        var result = await sales.CreateQrPaymentOrderAsync(request, 1, 10, false);

        Assert.Equal(ServiceStatus.Created, result.Status);
        var response = Assert.IsType<PaymentOrderCreateResponse>(result.Payload);
        Assert.Equal(20m, response.Amount);
        Assert.Equal(PaymentOrderStatus.AwaitingPayment, response.Status);
        Assert.False(response.Reused);

        var order = await db.PaymentOrders.SingleAsync();
        Assert.Equal(20m, order.Amount);
        Assert.Equal(PaymentOrderStatus.AwaitingPayment, order.Status);
        Assert.NotEqual("{}", order.SaleSnapshotJson);
        Assert.Single(await db.PaymentOrderItems.ToListAsync());
        Assert.Single(await db.InventoryReservations.ToListAsync());
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
        Assert.Empty(await db.Sales.ToListAsync());
        Assert.Empty(await db.Movements.ToListAsync());
    }

    [Fact]
    public async Task CreateQrOrder_is_idempotent_for_the_same_key_and_same_request()
    {
        await using var db = await CreateDatabaseAsync();
        var sales = CreateSaleService(db);
        var request = CreateRequest();

        var first = await sales.CreateQrPaymentOrderAsync(request, 1, 10, false);
        var retry = await sales.CreateQrPaymentOrderAsync(request, 1, 10, false);

        Assert.Equal(ServiceStatus.Created, first.Status);
        Assert.Equal(ServiceStatus.Ok, retry.Status);
        var firstResponse = Assert.IsType<PaymentOrderCreateResponse>(first.Payload);
        var retryResponse = Assert.IsType<PaymentOrderCreateResponse>(retry.Payload);
        Assert.Equal(firstResponse.PublicId, retryResponse.PublicId);
        Assert.True(retryResponse.Reused);
        Assert.Single(await db.PaymentOrders.ToListAsync());
        Assert.Single(await db.PaymentOrderItems.ToListAsync());
        Assert.Single(await db.InventoryReservations.ToListAsync());
    }

    [Fact]
    public async Task CreateQrOrder_rejects_reusing_an_idempotency_key_with_different_input()
    {
        await using var db = await CreateDatabaseAsync();
        var sales = CreateSaleService(db);
        var request = CreateRequest();

        var first = await sales.CreateQrPaymentOrderAsync(request, 1, 10, false);
        var changed = request with { Quantity = 1m };

        var retry = await sales.CreateQrPaymentOrderAsync(changed, 1, 10, false);

        Assert.Equal(ServiceStatus.Created, first.Status);
        Assert.Equal(ServiceStatus.Conflict, retry.Status);
        Assert.Single(await db.PaymentOrders.ToListAsync());
        Assert.Single(await db.InventoryReservations.ToListAsync());
    }

    [Fact]
    public async Task CreateQrOrder_requires_at_least_one_active_company_Izipay_account()
    {
        await using var db = await CreateDatabaseAsync(activePaymentAccount: false);
        var sales = CreateSaleService(db);

        var result = await sales.CreateQrPaymentOrderAsync(CreateRequest(), 1, 10, false);

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Empty(await db.PaymentOrders.ToListAsync());
        Assert.Empty(await db.InventoryReservations.ToListAsync());
    }

    [Fact]
    public async Task CreateQrOrder_supports_active_sandbox_and_production_accounts_together()
    {
        await using var db = await CreateDatabaseAsync();
        db.CompanyPaymentAccounts.Add(new CompanyPaymentAccount
        {
            Id = 501,
            CompanyId = 1,
            ProviderCode = PaymentProviderCodes.Izipay,
            Environment = PaymentProviderEnvironment.Production,
            MerchantCode = "PRODUCTION-MERCHANT",
            ProtectedCredentials = "test-protected-production-credentials",
            Status = CompanyPaymentAccountStatus.Active
        });
        await db.SaveChangesAsync();

        var sales = CreateSaleService(db);
        var result = await sales.CreateQrPaymentOrderAsync(CreateRequest(), 1, 10, false);

        Assert.Equal(ServiceStatus.Created, result.Status);
        Assert.Equal(2, await db.CompanyPaymentAccounts.CountAsync(x =>
            x.CompanyId == 1 &&
            x.ProviderCode == PaymentProviderCodes.Izipay &&
            x.Status == CompanyPaymentAccountStatus.Active));
        Assert.Single(await db.PaymentOrders.ToListAsync());
        Assert.Single(await db.InventoryReservations.ToListAsync());
    }

    [Fact]
    public async Task CreateQrOrder_rejects_direct_payment_type_selection_outside_checkout_flow()
    {
        Assert.False(SalePaymentResolver.TryResolve(
            null, null, PaymentType.IzipayQr, out _, out _));
        Assert.False(SalePaymentResolver.TryResolve(
            "IzipayQr", null, PaymentType.Efectivo, out _, out _));
    }

    [Fact]
    public async Task CancelQrOrder_releases_reservation_without_changing_physical_stock()
    {
        await using var db = await CreateDatabaseAsync();
        var sales = CreateSaleService(db);
        var created = await sales.CreateQrPaymentOrderAsync(CreateRequest(), 1, 10, false);
        var response = Assert.IsType<PaymentOrderCreateResponse>(created.Payload);

        var cancelled = await sales.CancelPaymentOrderAsync(response.PublicId, 1, 10, false);

        Assert.Equal(ServiceStatus.Ok, cancelled.Status);
        var order = await db.PaymentOrders.SingleAsync();
        Assert.Equal(PaymentOrderStatus.Cancelled, order.Status);
        Assert.NotNull(order.CancelledAtUtc);
        Assert.Equal(InventoryReservationStatus.Released, (await db.InventoryReservations.SingleAsync()).Status);
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
        Assert.Empty(await db.Sales.ToListAsync());
        Assert.Empty(await db.Movements.ToListAsync());
    }

    [Fact]
    public async Task PaymentOrder_read_is_restricted_to_the_creator_or_developer()
    {
        await using var db = await CreateDatabaseAsync();
        var sales = CreateSaleService(db);
        var created = await sales.CreateQrPaymentOrderAsync(CreateRequest(), 1, 10, false);
        var response = Assert.IsType<PaymentOrderCreateResponse>(created.Payload);

        var denied = await sales.GetPaymentOrderAsync(response.PublicId, 1, 11, false);
        var allowed = await sales.GetPaymentOrderAsync(response.PublicId, 1, 11, true);

        Assert.Equal(ServiceStatus.Forbid, denied.Status);
        Assert.Equal(ServiceStatus.Ok, allowed.Status);
        Assert.IsType<PaymentOrderReadResponse>(allowed.Payload);
    }

    [Fact]
    public async Task CreateQrOrder_reserves_the_requested_serialized_unit()
    {
        await using var db = await CreateDatabaseAsync(serialized: true, stock: 1m);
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
        var sales = CreateSaleService(db);
        var request = CreateRequest() with { Quantity = 1m, DetailIds = [700] };

        var result = await sales.CreateQrPaymentOrderAsync(request, 1, 10, false);

        Assert.Equal(ServiceStatus.Created, result.Status);
        var reservation = await db.InventoryReservations.SingleAsync();
        Assert.Equal(700, reservation.ArticleDetailId);
        Assert.Equal(InventoryReservationStatus.Active, reservation.Status);
        Assert.Equal(1m, (await db.Articles.SingleAsync()).Stock);
    }

    private static CreateQrPaymentOrderRequest CreateRequest(Guid? key = null) =>
        new(100, 2m, 10m, "Cliente prueba", "Checkout de prueba",
            key ?? Guid.NewGuid(), [], null, null);

    private static async Task<AppDbContext> CreateDatabaseAsync(
        bool activePaymentAccount = true,
        bool serialized = false,
        decimal stock = 5m)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var db = new AppDbContext(options);

        db.Companies.Add(new Company
        {
            Id = 1,
            BusinessName = "Empresa de prueba",
            Ruc = "20123456789",
            IsActive = true,
            RegistrationDate = DateTime.UtcNow
        });
        db.Users.Add(new User
        {
            Id = 10,
            CompanyId = 1,
            Username = "operador",
            RoleId = 2,
            IsActive = true,
            StatusId = 1
        });
        db.Inventories.Add(new Inventory
        {
            Id = 20,
            CompanyId = 1,
            UserId = 10,
            InventoryName = "Almacén",
            Username = "operador",
            CreationDate = DateTime.UtcNow,
            IsActive = true
        });
        db.Articles.Add(new Article
        {
            Id = 100,
            CompanyId = 1,
            InventoryId = 20,
            CategoryId = 1,
            BrandId = 1,
            Code = "ART-100",
            Name = "Artículo de prueba",
            Model = "Modelo",
            Tracking = serialized ? TrackingMode.Serialized : TrackingMode.Standard,
            Stock = stock,
            MeasurementUnit = "Unidad",
            RegistrationDate = DateTime.UtcNow,
            ActionId = 1,
            IsActive = true
        });
        db.CompanyPaymentAccounts.Add(new CompanyPaymentAccount
        {
            Id = 500,
            CompanyId = 1,
            ProviderCode = PaymentProviderCodes.Izipay,
            Environment = PaymentProviderEnvironment.Sandbox,
            MerchantCode = "TEST-MERCHANT",
            ProtectedCredentials = "test-protected-credentials",
            Status = activePaymentAccount
                ? CompanyPaymentAccountStatus.Active
                : CompanyPaymentAccountStatus.PendingSetup
        });

        db.Warehouses.Add(new Warehouse
        {
            Id = 800, CompanyId = 1, InventoryId = 20, Code = "MAIN",
            Name = "Almacén principal", IsDefault = true, IsActive = true,
            CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
        });
        db.WarehouseStocks.Add(new WarehouseStock
        {
            CompanyId = 1, WarehouseId = 800, ArticleId = 100,
            Quantity = stock, UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return db;
    }

    private static SaleService CreateSaleService(AppDbContext db)
    {
        var locks = new TestPessimisticLocks(db);
        var scope = new TestInventoryScope(db);
        var reservations = new InventoryReservationService(db, locks, scope);
        return new SaleService(new WorkFlow(db), db, locks, scope, reservations);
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
        public Task<Movement?> LockMovementAsync(int movementId, int companyId) => Task.FromResult<Movement?>(null);
        public Task<ArticleAssignment?> LockAssignmentAsync(int assignmentId, int companyId) =>
            Task.FromResult<ArticleAssignment?>(null);
        public Task<PasswordRecoveryRequest?> LockPasswordRecoveryByHashAsync(string tokenHash) =>
            Task.FromResult<PasswordRecoveryRequest?>(null);
        public Task<InventoryAPI.Models.RefreshSession?> LockRefreshSessionByHashAsync(string tokenHash) => Task.FromResult<InventoryAPI.Models.RefreshSession?>(null);
        public Task AcquirePasswordRecoveryUserLockAsync(int userId) => Task.CompletedTask;
        public Task<User?> LockUserAsync(int userId) => Task.FromResult<User?>(null);
        public Task AcquireCompanyAdvisoryLockAsync(int lockNamespace, int companyId) => Task.CompletedTask;
    }
}
