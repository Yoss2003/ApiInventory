using InventoryAPI.Data;
using InventoryAPI.Models.Payments;
using InventoryAPI.Repositories;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace InventoryAPI.Tests;

public sealed class PostgreSqlPaymentOrderExpirationTests
{
    [RequiresPostgresFact]
    public async Task Expiration_processor_persists_order_expiration_and_cancels_unsent_attempt_in_PostgreSQL()
    {
        var connectionString = Environment.GetEnvironmentVariable("OMNISTOCK_TEST_POSTGRES");
        Assert.False(string.IsNullOrWhiteSpace(connectionString));

        var fixture = await CreateDatabaseAsync(connectionString!);
        await using var admin = fixture.Admin;
        try
        {
            await SeedOrderAsync(fixture.Options, PaymentAttemptStatus.Created);

            await using var db = new AppDbContext(fixture.Options);
            var reservations = new InventoryReservationService(
                db,
                new PessimisticLockRepository(db),
                inventoryScope: null!);
            var processor = new PaymentOrderExpirationProcessor(db, reservations);

            var result = await processor.ProcessBatchAsync();

            Assert.Equal(1, result.ExaminedCount);
            Assert.Equal(1, result.ReleasedCount);
            Assert.Equal(0, result.DeferredCount);
            Assert.Equal(0, result.FailedCount);

            var order = await db.PaymentOrders.AsNoTracking().SingleAsync();
            var attempt = await db.PaymentAttempts.AsNoTracking().SingleAsync();
            Assert.Equal(PaymentOrderStatus.Expired, order.Status);
            Assert.Equal(PaymentAttemptStatus.Cancelled, attempt.Status);
            Assert.NotNull(attempt.CompletedAtUtc);
        }
        finally
        {
            await DropSchemaAsync(admin, fixture.Schema);
        }
    }

    [RequiresPostgresFact]
    public async Task Expiration_processor_keeps_pending_attempt_locked_in_PostgreSQL()
    {
        var connectionString = Environment.GetEnvironmentVariable("OMNISTOCK_TEST_POSTGRES");
        Assert.False(string.IsNullOrWhiteSpace(connectionString));

        var fixture = await CreateDatabaseAsync(connectionString!);
        await using var admin = fixture.Admin;
        try
        {
            await SeedOrderAsync(fixture.Options, PaymentAttemptStatus.Pending);

            await using var db = new AppDbContext(fixture.Options);
            var reservations = new InventoryReservationService(
                db,
                new PessimisticLockRepository(db),
                inventoryScope: null!);
            var processor = new PaymentOrderExpirationProcessor(db, reservations);

            var batch = await processor.ProcessBatchAsync();
            var explicitRelease = await reservations.ReleaseAsync(
                1,
                1,
                PaymentOrderStatus.Expired);

            Assert.Equal(0, batch.ExaminedCount);
            Assert.Equal(ServiceStatus.Conflict, explicitRelease.Status);
            Assert.Equal(
                PaymentOrderStatus.AwaitingPayment,
                (await db.PaymentOrders.AsNoTracking().SingleAsync()).Status);
            Assert.Equal(
                PaymentAttemptStatus.Pending,
                (await db.PaymentAttempts.AsNoTracking().SingleAsync()).Status);
        }
        finally
        {
            await DropSchemaAsync(admin, fixture.Schema);
        }
    }

    private static async Task<(NpgsqlConnection Admin, string Schema, DbContextOptions<AppDbContext> Options)>
        CreateDatabaseAsync(string connectionString)
    {
        var schema = "payment_expiration_" + Guid.NewGuid().ToString("N");
        var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();

        try
        {
            await using (var createSchema = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin))
                await createSchema.ExecuteNonQueryAsync();

            var scopedBuilder = new NpgsqlConnectionStringBuilder(connectionString)
            {
                SearchPath = schema
            };
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(scopedBuilder.ConnectionString)
                .Options;

            await using var setup = new AppDbContext(options);
            await setup.Database.ExecuteSqlRawAsync("""
                CREATE TABLE "PaymentOrders" (
                    "Id" integer PRIMARY KEY,
                    "PublicId" uuid NOT NULL,
                    "CompanyId" integer NOT NULL,
                    "CreatedByUserId" integer NOT NULL,
                    "IdempotencyKey" uuid NOT NULL,
                    "Amount" numeric(18,2) NOT NULL,
                    "Currency" character varying(3) NOT NULL,
                    "Status" character varying(32) NOT NULL,
                    "CustomerId" integer NULL,
                    "CustomerName" character varying(255) NULL,
                    "Notes" character varying(500) NULL,
                    "SaleSnapshotJson" jsonb NOT NULL,
                    "SaleId" integer NULL,
                    "CreatedAtUtc" timestamp with time zone NOT NULL,
                    "ExpiresAtUtc" timestamp with time zone NULL,
                    "PaidAtUtc" timestamp with time zone NULL,
                    "CancelledAtUtc" timestamp with time zone NULL,
                    "Version" integer NOT NULL
                )
                """);
            await setup.Database.ExecuteSqlRawAsync("""
                CREATE TABLE "PaymentAttempts" (
                    "Id" integer PRIMARY KEY,
                    "PaymentOrderId" integer NOT NULL,
                    "CompanyId" integer NOT NULL,
                    "CompanyPaymentAccountId" integer NOT NULL,
                    "ProviderCode" character varying(32) NOT NULL,
                    "AttemptNumber" integer NOT NULL,
                    "IdempotencyKey" uuid NOT NULL,
                    "Status" character varying(32) NOT NULL,
                    "ExternalReference" character varying(120) NULL,
                    "ExternalTransactionId" character varying(120) NULL,
                    "ProviderStatus" character varying(64) NULL,
                    "Amount" numeric(18,2) NOT NULL,
                    "Currency" character varying(3) NOT NULL,
                    "ProviderResponseJson" jsonb NULL,
                    "CreatedAtUtc" timestamp with time zone NOT NULL,
                    "ExpiresAtUtc" timestamp with time zone NULL,
                    "CompletedAtUtc" timestamp with time zone NULL
                )
                """);
            await setup.Database.ExecuteSqlRawAsync("""
                CREATE TABLE "InventoryReservations" (
                    "Id" integer PRIMARY KEY,
                    "PaymentOrderId" integer NOT NULL,
                    "CompanyId" integer NOT NULL,
                    "ArticleId" integer NOT NULL,
                    "ArticleDetailId" integer NULL,
                    "WarehouseId" integer NULL,
                    "Quantity" numeric(18,2) NOT NULL,
                    "Status" character varying(16) NOT NULL,
                    "CreatedAtUtc" timestamp with time zone NOT NULL,
                    "ExpiresAtUtc" timestamp with time zone NOT NULL,
                    "ReleasedAtUtc" timestamp with time zone NULL,
                    "ConsumedAtUtc" timestamp with time zone NULL
                )
                """);

            return (admin, schema, options);
        }
        catch
        {
            await DropSchemaAsync(admin, schema);
            await admin.DisposeAsync();
            throw;
        }
    }

    private static async Task SeedOrderAsync(
        DbContextOptions<AppDbContext> options,
        string attemptStatus)
    {
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "PaymentOrders"
            ("Id", "PublicId", "CompanyId", "CreatedByUserId", "IdempotencyKey",
             "Amount", "Currency", "Status", "SaleSnapshotJson", "CreatedAtUtc",
             "ExpiresAtUtc", "Version")
            VALUES
            ({1}, {Guid.NewGuid()}, {1}, {10}, {Guid.NewGuid()},
             {25m}, {"PEN"}, {"AwaitingPayment"}, {"{}"}::jsonb, {now.AddHours(-1)},
             {now.AddMinutes(-5)}, {0})
            """);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "PaymentAttempts"
            ("Id", "PaymentOrderId", "CompanyId", "CompanyPaymentAccountId",
             "ProviderCode", "AttemptNumber", "IdempotencyKey", "Status",
             "Amount", "Currency", "CreatedAtUtc")
            VALUES
            ({100}, {1}, {1}, {500}, {"IZIPAY"}, {1}, {Guid.NewGuid()},
             {attemptStatus}, {25m}, {"PEN"}, {now.AddMinutes(-10)})
            """);
    }

    private static async Task DropSchemaAsync(NpgsqlConnection admin, string schema)
    {
        await using var dropSchema = new NpgsqlCommand(
            $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE",
            admin);
        await dropSchema.ExecuteNonQueryAsync();
    }

    private sealed record DatabaseFixture(
        NpgsqlConnection Admin,
        string Schema,
        DbContextOptions<AppDbContext> Options);
}
