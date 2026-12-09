using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.Payments;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Security;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;

namespace InventoryAPI.Tests;

public sealed class PaymentAttemptServiceTests
{
    private const int CompanyId = 1;
    private const int UserId = 10;
    private const int OrderId = 300;
    private const int SandboxAccountId = 500;
    private const int ProductionAccountId = 501;
    private static readonly Guid OrderPublicId = Guid.Parse("4aa88a5e-4702-4d2f-a2a7-c4bfca8b3147");
    private const string CredentialsJson = """{ "merchantSecret": "test-only-secret" }""";

    [Fact]
    public async Task Create_attempt_persists_local_created_state_without_provider_data_or_sale()
    {
        await using var db = await CreateDatabaseAsync();
        var service = CreateService(db);

        var result = await service.CreateAsync(OrderPublicId, CompanyId, UserId, false, CreateRequest());

        Assert.Equal(ServiceStatus.Created, result.Status);
        var response = Assert.IsType<PaymentAttemptCreateResponse>(result.Payload);
        Assert.Equal(1, response.AttemptNumber);
        Assert.Equal(PaymentProviderEnvironment.Sandbox, response.Environment);
        Assert.Equal(PaymentAttemptStatus.Created, response.Status);
        Assert.Equal(30m, response.Amount);
        Assert.False(response.Reused);

        var attempt = await db.PaymentAttempts.SingleAsync();
        Assert.Equal(SandboxAccountId, attempt.CompanyPaymentAccountId);
        Assert.Null(attempt.ExternalReference);
        Assert.Null(attempt.ExternalTransactionId);
        Assert.Null(attempt.ProviderStatus);
        Assert.Null(attempt.ProviderResponseJson);
        Assert.Null(attempt.ExpiresAtUtc);
        Assert.Equal(PaymentOrderStatus.AwaitingPayment, (await db.PaymentOrders.SingleAsync()).Status);
        Assert.Equal(3m, (await db.Articles.SingleAsync()).Stock);
        Assert.Empty(await db.Sales.ToListAsync());
        Assert.Empty(await db.Movements.ToListAsync());
    }

    [Fact]
    public async Task Create_attempt_is_idempotent_for_same_order_environment_and_operation_key()
    {
        await using var db = await CreateDatabaseAsync();
        var service = CreateService(db);
        var request = CreateRequest();

        var first = await service.CreateAsync(OrderPublicId, CompanyId, UserId, false, request);
        var retry = await service.CreateAsync(OrderPublicId, CompanyId, UserId, false, request);

        Assert.Equal(ServiceStatus.Created, first.Status);
        Assert.Equal(ServiceStatus.Ok, retry.Status);
        Assert.Equal(
            Assert.IsType<PaymentAttemptCreateResponse>(first.Payload).AttemptId,
            Assert.IsType<PaymentAttemptCreateResponse>(retry.Payload).AttemptId);
        Assert.True(Assert.IsType<PaymentAttemptCreateResponse>(retry.Payload).Reused);
        Assert.Single(await db.PaymentAttempts.ToListAsync());
    }

    [Fact]
    public async Task Reusing_operation_key_for_a_different_environment_is_rejected()
    {
        await using var db = await CreateDatabaseAsync(includeProduction: true);
        var service = CreateService(db, allowProduction: true);
        var key = Guid.NewGuid();

        var sandbox = await service.CreateAsync(
            OrderPublicId, CompanyId, UserId, false, CreateRequest(PaymentProviderEnvironment.Sandbox, key));
        var production = await service.CreateAsync(
            OrderPublicId, CompanyId, UserId, false, CreateRequest(PaymentProviderEnvironment.Production, key));

        Assert.Equal(ServiceStatus.Created, sandbox.Status);
        Assert.Equal(ServiceStatus.Conflict, production.Status);
        Assert.Single(await db.PaymentAttempts.ToListAsync());
    }

    [Theory]
    [InlineData(PaymentAttemptStatus.Created)]
    [InlineData(PaymentAttemptStatus.Pending)]
    [InlineData(PaymentAttemptStatus.Approved)]
    [InlineData(PaymentAttemptStatus.ReviewRequired)]
    public async Task Non_terminal_or_unsubmitted_attempt_blocks_a_second_attempt(string status)
    {
        await using var db = await CreateDatabaseAsync();
        AddAttempt(db, status, 1);
        var service = CreateService(db);

        var result = await service.CreateAsync(OrderPublicId, CompanyId, UserId, false, CreateRequest());

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Single(await db.PaymentAttempts.ToListAsync());
    }

    [Theory]
    [InlineData(PaymentAttemptStatus.Rejected)]
    [InlineData(PaymentAttemptStatus.Expired)]
    [InlineData(PaymentAttemptStatus.Cancelled)]
    public async Task Retry_is_allowed_only_after_a_terminal_attempt_and_increments_attempt_number(string status)
    {
        await using var db = await CreateDatabaseAsync();
        AddAttempt(db, status, 1);
        var service = CreateService(db);

        var result = await service.CreateAsync(OrderPublicId, CompanyId, UserId, false, CreateRequest());

        Assert.Equal(ServiceStatus.Created, result.Status);
        var response = Assert.IsType<PaymentAttemptCreateResponse>(result.Payload);
        Assert.Equal(2, response.AttemptNumber);
        Assert.Equal(2, await db.PaymentAttempts.CountAsync());
    }

    [Fact]
    public async Task Production_is_disabled_by_default_even_when_the_affiliation_is_active()
    {
        await using var db = await CreateDatabaseAsync(includeProduction: true);
        var service = CreateService(db);

        var result = await service.CreateAsync(
            OrderPublicId,
            CompanyId,
            UserId,
            false,
            CreateRequest(PaymentProviderEnvironment.Production));

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Empty(await db.PaymentAttempts.ToListAsync());
    }

    [Fact]
    public async Task Explicitly_enabled_production_attempt_uses_the_production_account()
    {
        await using var db = await CreateDatabaseAsync(includeProduction: true);
        var service = CreateService(db, allowProduction: true);

        var result = await service.CreateAsync(
            OrderPublicId,
            CompanyId,
            UserId,
            false,
            CreateRequest(PaymentProviderEnvironment.Production));

        Assert.Equal(ServiceStatus.Created, result.Status);
        var attempt = await db.PaymentAttempts.SingleAsync();
        Assert.Equal(ProductionAccountId, attempt.CompanyPaymentAccountId);
        Assert.Equal(PaymentProviderEnvironment.Production,
            Assert.IsType<PaymentAttemptCreateResponse>(result.Payload).Environment);
    }

    [Fact]
    public async Task Tampered_or_wrong_context_credentials_are_not_accepted()
    {
        await using var db = await CreateDatabaseAsync();
        var account = await db.CompanyPaymentAccounts.SingleAsync();
        account.ProtectedCredentials = "not-a-valid-envelope";
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var result = await service.CreateAsync(OrderPublicId, CompanyId, UserId, false, CreateRequest());

        Assert.Equal(ServiceStatus.ServiceUnavailable, result.Status);
        Assert.Empty(await db.PaymentAttempts.ToListAsync());
    }

    [Fact]
    public async Task Expired_order_or_released_reservation_cannot_start_an_attempt()
    {
        await using var db = await CreateDatabaseAsync();
        var order = await db.PaymentOrders.SingleAsync();
        order.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var expired = await service.CreateAsync(OrderPublicId, CompanyId, UserId, false, CreateRequest());
        Assert.Equal(ServiceStatus.Conflict, expired.Status);

        order.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5);
        var reservation = await db.InventoryReservations.SingleAsync();
        reservation.Status = InventoryReservationStatus.Released;
        await db.SaveChangesAsync();

        var released = await service.CreateAsync(
            OrderPublicId, CompanyId, UserId, false, CreateRequest(key: Guid.NewGuid()));
        Assert.Equal(ServiceStatus.Conflict, released.Status);
        Assert.Empty(await db.PaymentAttempts.ToListAsync());
    }

    [Fact]
    public async Task Attempt_read_is_scoped_to_order_company_and_creator_or_developer()
    {
        await using var db = await CreateDatabaseAsync();
        var service = CreateService(db);
        var created = await service.CreateAsync(OrderPublicId, CompanyId, UserId, false, CreateRequest());
        var attemptId = Assert.IsType<PaymentAttemptCreateResponse>(created.Payload).AttemptId;

        var denied = await service.GetAsync(OrderPublicId, attemptId, CompanyId, UserId + 1, false);
        var allowed = await service.GetAsync(OrderPublicId, attemptId, CompanyId, UserId + 1, true);
        var wrongOrder = await service.GetAsync(Guid.NewGuid(), attemptId, CompanyId, UserId, false);

        Assert.Equal(ServiceStatus.Forbid, denied.Status);
        Assert.Equal(ServiceStatus.Ok, allowed.Status);
        Assert.Equal(ServiceStatus.NotFound, wrongOrder.Status);
        Assert.IsType<PaymentAttemptReadResponse>(allowed.Payload);
    }


    [Fact]
    public async Task Dispatch_transition_commits_pending_before_any_provider_data_exists()
    {
        await using var db = await CreateDatabaseAsync();
        var created = await CreateService(db).CreateAsync(
            OrderPublicId, CompanyId, UserId, false, CreateRequest());
        var attemptId = Assert.IsType<PaymentAttemptCreateResponse>(created.Payload).AttemptId;

        var result = await new PaymentAttemptDispatchService(db, new TestLocks(db))
            .MarkPendingForDispatchAsync(CompanyId, attemptId);

        Assert.Equal(ServiceStatus.Ok, result.Status);
        var response = Assert.IsType<PaymentAttemptDispatchResponse>(result.Payload);
        Assert.Equal(attemptId, response.AttemptId);
        Assert.Equal(PaymentAttemptStatus.Pending, response.Status);

        var attempt = await db.PaymentAttempts.SingleAsync();
        Assert.Equal(PaymentAttemptStatus.Pending, attempt.Status);
        Assert.Null(attempt.ExternalReference);
        Assert.Null(attempt.ExternalTransactionId);
        Assert.Null(attempt.ProviderResponseJson);
        Assert.Null(attempt.ExpiresAtUtc);
        Assert.Equal(PaymentOrderStatus.AwaitingPayment, (await db.PaymentOrders.SingleAsync()).Status);
        Assert.Equal(InventoryReservationStatus.Active, (await db.InventoryReservations.SingleAsync()).Status);
        Assert.Equal(3m, (await db.Articles.SingleAsync()).Stock);
        Assert.Empty(await db.Sales.ToListAsync());
    }

    [Fact]
    public async Task Dispatch_transition_cannot_be_repeated_after_pending_was_persisted()
    {
        await using var db = await CreateDatabaseAsync();
        var created = await CreateService(db).CreateAsync(
            OrderPublicId, CompanyId, UserId, false, CreateRequest());
        var attemptId = Assert.IsType<PaymentAttemptCreateResponse>(created.Payload).AttemptId;
        var service = new PaymentAttemptDispatchService(db, new TestLocks(db));

        var first = await service.MarkPendingForDispatchAsync(CompanyId, attemptId);
        var repeated = await service.MarkPendingForDispatchAsync(CompanyId, attemptId);

        Assert.Equal(ServiceStatus.Ok, first.Status);
        Assert.Equal(ServiceStatus.Conflict, repeated.Status);
        Assert.Equal(PaymentAttemptStatus.Pending, (await db.PaymentAttempts.SingleAsync()).Status);
        Assert.Single(await db.PaymentAttempts.ToListAsync());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Dispatch_transition_requires_an_unexpired_order_and_active_reservation(
        bool expireOrder,
        bool expireReservation)
    {
        await using var db = await CreateDatabaseAsync();
        var created = await CreateService(db).CreateAsync(
            OrderPublicId, CompanyId, UserId, false, CreateRequest());
        var attemptId = Assert.IsType<PaymentAttemptCreateResponse>(created.Payload).AttemptId;
        if (expireOrder)
        {
            var order = await db.PaymentOrders.SingleAsync();
            order.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        }
        if (expireReservation)
        {
            var reservation = await db.InventoryReservations.SingleAsync();
            reservation.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        }
        await db.SaveChangesAsync();

        var result = await new PaymentAttemptDispatchService(db, new TestLocks(db))
            .MarkPendingForDispatchAsync(CompanyId, attemptId);

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Equal(PaymentAttemptStatus.Created, (await db.PaymentAttempts.SingleAsync()).Status);
    }

    [Fact]
    public async Task Dispatch_transition_does_not_disclose_attempts_from_another_company()
    {
        await using var db = await CreateDatabaseAsync();
        var created = await CreateService(db).CreateAsync(
            OrderPublicId, CompanyId, UserId, false, CreateRequest());
        var attemptId = Assert.IsType<PaymentAttemptCreateResponse>(created.Payload).AttemptId;

        var result = await new PaymentAttemptDispatchService(db, new TestLocks(db))
            .MarkPendingForDispatchAsync(CompanyId + 1, attemptId);

        Assert.Equal(ServiceStatus.NotFound, result.Status);
        Assert.Equal(PaymentAttemptStatus.Created, (await db.PaymentAttempts.SingleAsync()).Status);
    }

    private static CreatePaymentAttemptRequest CreateRequest(
        string environment = PaymentProviderEnvironment.Sandbox,
        Guid? key = null) =>
        new()
        {
            Environment = environment,
            OperationKey = key ?? Guid.NewGuid()
        };

    private static PaymentAttemptService CreateService(AppDbContext db, bool allowProduction = false)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:AllowProductionAttempts"] = allowProduction ? "true" : "false"
            })
            .Build();
        return new PaymentAttemptService(db, new TestLocks(db), CreateProtector(), configuration);
    }

    private static PaymentCredentialProtector CreateProtector() =>
        new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PaymentCredentials:CurrentKeyId"] = "test-key",
                ["PaymentCredentials:Keys:test-key"] =
                    Convert.ToBase64String(Enumerable.Range(1, 32).Select(x => (byte)x).ToArray())
            })
            .Build());

    private static async Task<AppDbContext> CreateDatabaseAsync(bool includeProduction = false)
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
            Id = 100,
            CompanyId = CompanyId,
            InventoryId = 20,
            CategoryId = 1,
            BrandId = 1,
            Code = "ART-100",
            Name = "Artículo de prueba",
            Model = "Modelo",
            Tracking = TrackingMode.Standard,
            Stock = 3m,
            MeasurementUnit = "Unidad",
            RegistrationDate = DateTime.UtcNow,
            ActionId = 1,
            IsActive = true
        });
        db.PaymentOrders.Add(new PaymentOrder
        {
            Id = OrderId,
            PublicId = OrderPublicId,
            CompanyId = CompanyId,
            CreatedByUserId = UserId,
            IdempotencyKey = Guid.NewGuid(),
            Amount = 30m,
            Currency = "PEN",
            Status = PaymentOrderStatus.AwaitingPayment,
            SaleSnapshotJson = "{}",
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5)
        });
        var protector = CreateProtector();
        db.CompanyPaymentAccounts.Add(new CompanyPaymentAccount
        {
            Id = SandboxAccountId,
            CompanyId = CompanyId,
            ProviderCode = PaymentProviderCodes.Izipay,
            Environment = PaymentProviderEnvironment.Sandbox,
            MerchantCode = "SANDBOX-MERCHANT",
            ProtectedCredentials = protector.Protect(CredentialsJson,
                new PaymentCredentialProtectionContext(
                    CompanyId, PaymentProviderCodes.Izipay,
                    PaymentProviderEnvironment.Sandbox, "SANDBOX-MERCHANT")),
            Status = CompanyPaymentAccountStatus.Active
        });
        if (includeProduction)
        {
            db.CompanyPaymentAccounts.Add(new CompanyPaymentAccount
            {
                Id = ProductionAccountId,
                CompanyId = CompanyId,
                ProviderCode = PaymentProviderCodes.Izipay,
                Environment = PaymentProviderEnvironment.Production,
                MerchantCode = "PRODUCTION-MERCHANT",
                ProtectedCredentials = protector.Protect(CredentialsJson,
                    new PaymentCredentialProtectionContext(
                        CompanyId, PaymentProviderCodes.Izipay,
                        PaymentProviderEnvironment.Production, "PRODUCTION-MERCHANT")),
                Status = CompanyPaymentAccountStatus.Active
            });
        }
        db.InventoryReservations.Add(new InventoryReservation
        {
            Id = 600,
            PaymentOrderId = OrderId,
            CompanyId = CompanyId,
            ArticleId = 100,
            Quantity = 3m,
            Status = InventoryReservationStatus.Active,
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5)
        });

        await db.SaveChangesAsync();
        return db;
    }

    private static void AddAttempt(AppDbContext db, string status, int number)
    {
        db.PaymentAttempts.Add(new PaymentAttempt
        {
            PaymentOrderId = OrderId,
            CompanyId = CompanyId,
            CompanyPaymentAccountId = SandboxAccountId,
            ProviderCode = PaymentProviderCodes.Izipay,
            AttemptNumber = number,
            IdempotencyKey = Guid.NewGuid(),
            Status = status,
            Amount = 30m,
            Currency = "PEN",
            CreatedAtUtc = DateTime.UtcNow
        });
        db.SaveChanges();
    }

    private sealed class TestLocks(AppDbContext db) : IPessimisticLockRepository
    {
        public Task<PaymentOrder?> LockPaymentOrderAsync(int paymentOrderId, int companyId) =>
            db.PaymentOrders.SingleOrDefaultAsync(x => x.Id == paymentOrderId && x.CompanyId == companyId);

        public Task<Article?> LockArticleAsync(int articleId, int companyId) =>
            db.Articles.SingleOrDefaultAsync(x => x.Id == articleId && x.CompanyId == companyId);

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
