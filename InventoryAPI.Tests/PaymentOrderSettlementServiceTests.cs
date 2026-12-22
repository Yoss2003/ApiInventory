using System.Text.Json;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.Payments;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InventoryAPI.Tests;

public sealed class PaymentOrderSettlementServiceTests
{
    private const int CompanyId = 1;
    private const int UserId = 10;
    private const int OrderId = 300;
    private const int AttemptId = 700;
    private const int ArticleId = 100;
    private const int AccountId = 500;
    private static readonly Guid OperationKey = Guid.Parse("fac6a7f2-d387-4f0c-bd2b-23e75e86f20c");

    [Fact]
    public async Task Verified_approval_creates_sale_and_consumes_reservation_atomically()
    {
        await using var db = await CreateDatabaseAsync();
        var service = CreateService(db);

        var result = await service.SettleVerifiedApprovalAsync(CompanyId, Approval());

        Assert.Equal(ServiceStatus.Ok, result.Status);
        var response = Assert.IsType<PaymentOrderSettlementResponse>(result.Payload);
        Assert.False(response.Reused);

        var order = await db.PaymentOrders.SingleAsync();
        var attempt = await db.PaymentAttempts.SingleAsync();
        var sale = await db.Sales.Include(x => x.SaleDetails).SingleAsync();
        var reservation = await db.InventoryReservations.SingleAsync();

        Assert.Equal(PaymentOrderStatus.Paid, order.Status);
        Assert.Equal(sale.Id, order.SaleId);
        Assert.NotNull(order.PaidAtUtc);
        Assert.Equal(PaymentAttemptStatus.Approved, attempt.Status);
        Assert.Equal("TX-1001", attempt.ExternalTransactionId);
        Assert.Equal("ORD-1001", attempt.ExternalReference);
        Assert.Equal(PaymentType.IzipayQr, sale.PaymentType);
        Assert.Equal(20m, sale.TotalAmount);
        Assert.Equal(20m, sale.AmountReceived);
        Assert.Single(sale.SaleDetails);
        Assert.Equal(3m, (await db.Articles.SingleAsync()).Stock);
        Assert.Equal(InventoryReservationStatus.Consumed, reservation.Status);
        Assert.Single(await db.Movements.ToListAsync());
        Assert.Single(await db.SaleOperations.ToListAsync());
    }

    [Fact]
    public async Task Duplicate_verified_approval_is_idempotent_and_does_not_repeat_stock_or_sale()
    {
        await using var db = await CreateDatabaseAsync();
        var service = CreateService(db);

        var first = await service.SettleVerifiedApprovalAsync(CompanyId, Approval());
        var retry = await service.SettleVerifiedApprovalAsync(CompanyId, Approval());

        Assert.Equal(ServiceStatus.Ok, first.Status);
        Assert.Equal(ServiceStatus.Ok, retry.Status);
        Assert.True(Assert.IsType<PaymentOrderSettlementResponse>(retry.Payload).Reused);
        Assert.Single(await db.Sales.ToListAsync());
        Assert.Single(await db.Movements.ToListAsync());
        Assert.Equal(3m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task Amount_mismatch_moves_order_to_review_without_creating_sale_or_consuming_stock()
    {
        await using var db = await CreateDatabaseAsync();
        var service = CreateService(db);

        var result = await service.SettleVerifiedApprovalAsync(
            CompanyId, Approval() with { Amount = 19.99m });

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Equal(PaymentOrderStatus.ReviewRequired, (await db.PaymentOrders.SingleAsync()).Status);
        Assert.Equal(PaymentAttemptStatus.ReviewRequired, (await db.PaymentAttempts.SingleAsync()).Status);
        Assert.Equal(InventoryReservationStatus.Active, (await db.InventoryReservations.SingleAsync()).Status);
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
        Assert.Empty(await db.Sales.ToListAsync());
        Assert.Empty(await db.Movements.ToListAsync());
    }

    [Fact]
    public async Task Approval_after_payment_order_reservation_expiry_requires_review_without_creating_sale()
    {
        await using var db = await CreateDatabaseAsync();
        var order = await db.PaymentOrders.SingleAsync();
        order.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        var result = await CreateService(db).SettleVerifiedApprovalAsync(CompanyId, Approval());

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Equal(PaymentOrderStatus.ReviewRequired, (await db.PaymentOrders.SingleAsync()).Status);
        Assert.Equal(PaymentAttemptStatus.ReviewRequired, (await db.PaymentAttempts.SingleAsync()).Status);
        Assert.Equal(InventoryReservationStatus.Active, (await db.InventoryReservations.SingleAsync()).Status);
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
        Assert.Empty(await db.Sales.ToListAsync());
        Assert.Empty(await db.Movements.ToListAsync());
    }

    [Fact]
    public async Task Approval_after_reservation_expiry_requires_review_without_creating_sale()
    {
        await using var db = await CreateDatabaseAsync();
        var reservation = await db.InventoryReservations.SingleAsync();
        reservation.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        var result = await CreateService(db).SettleVerifiedApprovalAsync(CompanyId, Approval());

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Equal(PaymentOrderStatus.ReviewRequired, (await db.PaymentOrders.SingleAsync()).Status);
        Assert.Equal(InventoryReservationStatus.Active, (await db.InventoryReservations.SingleAsync()).Status);
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
        Assert.Empty(await db.Sales.ToListAsync());
    }

    [Fact]
    public async Task Merchant_mismatch_moves_attempt_to_review_without_attaching_foreign_transaction_ids()
    {
        await using var db = await CreateDatabaseAsync();
        var service = CreateService(db);

        var result = await service.SettleVerifiedApprovalAsync(
            CompanyId, Approval() with { MerchantCode = "OTHER-MERCHANT" });

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        var attempt = await db.PaymentAttempts.SingleAsync();
        Assert.Equal(PaymentAttemptStatus.ReviewRequired, attempt.Status);
        Assert.Null(attempt.ExternalTransactionId);
        Assert.Equal(PaymentOrderStatus.ReviewRequired, (await db.PaymentOrders.SingleAsync()).Status);
        Assert.Empty(await db.Sales.ToListAsync());
        Assert.Equal(5m, (await db.Articles.SingleAsync()).Stock);
    }

    [Fact]
    public async Task Created_attempt_cannot_be_settled_as_if_it_had_been_sent_to_provider()
    {
        await using var db = await CreateDatabaseAsync();
        var attempt = await db.PaymentAttempts.SingleAsync();
        attempt.Status = PaymentAttemptStatus.Created;
        await db.SaveChangesAsync();

        var result = await CreateService(db).SettleVerifiedApprovalAsync(CompanyId, Approval());

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Equal(PaymentAttemptStatus.ReviewRequired, (await db.PaymentAttempts.SingleAsync()).Status);
        Assert.Equal(PaymentOrderStatus.ReviewRequired, (await db.PaymentOrders.SingleAsync()).Status);
        Assert.Empty(await db.Sales.ToListAsync());
    }

    [Fact]
    public async Task Serialized_reservation_creates_sale_and_marks_reserved_unit_as_sold()
    {
        await using var db = await CreateDatabaseAsync(serialized: true);
        var result = await CreateService(db).SettleVerifiedApprovalAsync(
            CompanyId, Approval() with { Amount = 10m });

        Assert.Equal(ServiceStatus.Ok, result.Status);
        Assert.Equal(0m, (await db.Articles.SingleAsync()).Stock);
        Assert.Equal(InventoryReservationStatus.Consumed, (await db.InventoryReservations.SingleAsync()).Status);
        var operation = await db.ArticleUnitOperations.SingleAsync();
        Assert.Equal(700, operation.ArticleDetailId);
        Assert.NotNull(operation.SaleId);
    }

    private static VerifiedPaymentApproval Approval(decimal amount = 20m) =>
        new(AttemptId, "TEST-MERCHANT", "ORD-1001", "TX-1001", amount, "PEN", "APPROVED");

    private static PaymentOrderSettlementService CreateService(AppDbContext db)
    {
        var locks = new TestLocks(db);
        var scope = new TestInventoryScope(db);
        var reservations = new InventoryReservationService(db, locks, scope);
        return new PaymentOrderSettlementService(db, locks, reservations);
    }

    private static async Task<AppDbContext> CreateDatabaseAsync(bool serialized = false)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var db = new AppDbContext(options);

        db.Companies.Add(new Company
        {
            Id = CompanyId,
            BusinessName = "Empresa de prueba",
            Ruc = "20123456789",
            IsActive = true,
            RegistrationDate = DateTime.UtcNow
        });
        db.Users.Add(new User
        {
            Id = UserId,
            CompanyId = CompanyId,
            Username = "operador",
            RoleId = 2,
            IsActive = true,
            StatusId = 1
        });
        db.Inventories.Add(new Inventory
        {
            Id = 20,
            CompanyId = CompanyId,
            UserId = UserId,
            InventoryName = "Almacén",
            Username = "operador",
            CreationDate = DateTime.UtcNow,
            IsActive = true
        });
        db.Articles.Add(new Article
        {
            Id = ArticleId,
            CompanyId = CompanyId,
            InventoryId = 20,
            CategoryId = 1,
            BrandId = 1,
            Code = "ART-100",
            Name = "Artículo de prueba",
            Model = "Modelo",
            Tracking = serialized ? TrackingMode.Serialized : TrackingMode.Standard,
            Stock = serialized ? 1m : 5m,
            MeasurementUnit = "Unidad",
            RegistrationDate = DateTime.UtcNow,
            ActionId = 1,
            IsActive = true
        });
        db.Warehouses.Add(new Warehouse
        {
            Id = 800,
            CompanyId = CompanyId,
            InventoryId = 20,
            Code = "MAIN",
            Name = "Almacén principal",
            IsDefault = true,
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        db.WarehouseStocks.Add(new WarehouseStock
        {
            CompanyId = CompanyId,
            WarehouseId = 800,
            ArticleId = ArticleId,
            Quantity = serialized ? 1m : 5m,
            UpdatedAtUtc = DateTime.UtcNow
        });
        db.CompanyPaymentAccounts.Add(new CompanyPaymentAccount
        {
            Id = AccountId,
            CompanyId = CompanyId,
            ProviderCode = PaymentProviderCodes.Izipay,
            Environment = PaymentProviderEnvironment.Sandbox,
            MerchantCode = "TEST-MERCHANT",
            ProtectedCredentials = "test-protected-credentials",
            Status = CompanyPaymentAccountStatus.Active
        });

        var amount = serialized ? 10m : 20m;
        var quantity = serialized ? 1m : 2m;
        var detailIds = serialized ? new[] { 700 } : Array.Empty<int>();
        var snapshot = new PaymentOrderSaleSnapshot(
            UserId,
            CompanyId,
            OperationKey,
            ArticleId,
            quantity,
            10m,
            10m,
            amount,
            "Cliente prueba",
            null,
            "Checkout de prueba",
            null,
            null,
            null,
            null,
            null,
            0m,
            detailIds,
            "A4C3F0F02A2D9F6B2A5B7E4B3A1D5C6F");
        db.PaymentOrders.Add(new PaymentOrder
        {
            Id = OrderId,
            PublicId = Guid.Parse("b6d6684b-49d6-42f6-9a6a-c8aab213a04c"),
            CompanyId = CompanyId,
            CreatedByUserId = UserId,
            IdempotencyKey = OperationKey,
            Amount = amount,
            Currency = "PEN",
            Status = PaymentOrderStatus.AwaitingPayment,
            CustomerName = "Cliente prueba",
            Notes = "Checkout de prueba",
            SaleSnapshotJson = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5)
        });
        db.PaymentOrderItems.Add(new PaymentOrderItem
        {
            Id = 400,
            PaymentOrderId = OrderId,
            CompanyId = CompanyId,
            ArticleId = ArticleId,
            Quantity = quantity,
            UnitPrice = 10m,
            LineTotal = amount,
            TrackingModeSnapshot = serialized ? "Serialized" : "Standard",
            ArticleNameSnapshot = "Artículo de prueba",
            ArticleCodeSnapshot = "ART-100"
        });
        db.PaymentAttempts.Add(new PaymentAttempt
        {
            Id = AttemptId,
            PaymentOrderId = OrderId,
            CompanyId = CompanyId,
            CompanyPaymentAccountId = AccountId,
            ProviderCode = PaymentProviderCodes.Izipay,
            AttemptNumber = 1,
            IdempotencyKey = Guid.NewGuid(),
            Status = PaymentAttemptStatus.Pending,
            Amount = amount,
            Currency = "PEN",
            CreatedAtUtc = DateTime.UtcNow
        });
        db.InventoryReservations.Add(new InventoryReservation
        {
            Id = 600,
            PaymentOrderId = OrderId,
            CompanyId = CompanyId,
            ArticleId = ArticleId,
            ArticleDetailId = serialized ? 700 : null,
            WarehouseId = 800,
            Quantity = quantity,
            Status = InventoryReservationStatus.Active,
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5)
        });
        if (serialized)
        {
            db.Set<ArticleDetails>().Add(new ArticleDetails
            {
                Id = 700,
                ArticleId = ArticleId,
                SerialNumber = "SER-700",
                IsActive = true,
                RegistrationDate = DateTime.UtcNow
            });
        }

        await db.SaveChangesAsync();
        return db;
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

    private sealed class TestLocks(AppDbContext db) : IPessimisticLockRepository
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
