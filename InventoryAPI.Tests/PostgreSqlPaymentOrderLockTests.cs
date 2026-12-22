using InventoryAPI.Data;
using InventoryAPI.Repositories;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace InventoryAPI.Tests;

public sealed class RequiresPostgresFactAttribute : FactAttribute
{
    public RequiresPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNISTOCK_TEST_POSTGRES")))
            Skip = "Configura OMNISTOCK_TEST_POSTGRES para ejecutar las pruebas de integración PostgreSQL.";
    }
}

public sealed class PostgreSqlPaymentOrderLockTests
{
    [RequiresPostgresFact]
    public async Task Payment_order_for_update_blocks_a_concurrent_writer_until_transaction_finishes()
    {
        var connectionString = Environment.GetEnvironmentVariable("OMNISTOCK_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString))
            return;

        var schema = "payment_lock_" + Guid.NewGuid().ToString("N");
        var adminBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        var scopedBuilder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            SearchPath = schema
        };

        await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
        await admin.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin))
                await createSchema.ExecuteNonQueryAsync();

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(scopedBuilder.ConnectionString)
                .Options;

            await using (var setup = new AppDbContext(options))
            {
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
                await setup.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "PaymentOrders"
                    ("Id", "PublicId", "CompanyId", "CreatedByUserId", "IdempotencyKey",
                     "Amount", "Currency", "Status", "SaleSnapshotJson", "CreatedAtUtc", "Version")
                    VALUES
                    ({1}, {Guid.NewGuid()}, {7}, {11}, {Guid.NewGuid()},
                     {25m}, {"PEN"}, {"AwaitingPayment"}, {"{}"}::jsonb, {DateTime.UtcNow}, {0})
                    """);
            }

            await using var firstContext = new AppDbContext(options);
            await using var secondContext = new AppDbContext(options);
            await using var firstTransaction = await firstContext.Database.BeginTransactionAsync();
            var firstLock = await new PessimisticLockRepository(firstContext).LockPaymentOrderAsync(1, 7);
            Assert.NotNull(firstLock);

            await using var secondTransaction = await secondContext.Database.BeginTransactionAsync();
            var secondLockTask = new PessimisticLockRepository(secondContext).LockPaymentOrderAsync(1, 7);

            await Task.Delay(TimeSpan.FromMilliseconds(200));
            Assert.False(secondLockTask.IsCompleted,
                "La segunda transacción obtuvo el bloqueo antes de que terminara la primera.");

            await firstTransaction.CommitAsync();
            var secondLock = await secondLockTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(secondLock);
            await secondTransaction.CommitAsync();
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", admin);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }
}
