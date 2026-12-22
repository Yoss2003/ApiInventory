using InventoryAPI.Data;
using InventoryAPI.Repositories;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace InventoryAPI.Tests;

public sealed class PostgreSqlPasswordRecoveryLockTests
{
    [RequiresPostgresFact]
    public async Task Password_recovery_lock_serializes_requests_for_the_same_user()
    {
        var connectionString = Environment.GetEnvironmentVariable("OMNISTOCK_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString))
            return;

        var schema = "password_recovery_lock_" + Guid.NewGuid().ToString("N");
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

            await using var firstContext = new AppDbContext(options);
            await using var secondContext = new AppDbContext(options);
            await using var firstTransaction = await firstContext.Database.BeginTransactionAsync();
            await new PessimisticLockRepository(firstContext).AcquirePasswordRecoveryUserLockAsync(42);

            await using var secondTransaction = await secondContext.Database.BeginTransactionAsync();
            var secondLockTask = new PessimisticLockRepository(secondContext)
                .AcquirePasswordRecoveryUserLockAsync(42);

            await Task.Delay(TimeSpan.FromMilliseconds(200));
            Assert.False(secondLockTask.IsCompleted,
                "La segunda solicitud obtuvo el bloqueo antes de que terminara la primera.");

            await firstTransaction.CommitAsync();
            await secondLockTask.WaitAsync(TimeSpan.FromSeconds(5));
            await secondTransaction.CommitAsync();
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", admin);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    [RequiresPostgresFact]
    public async Task Refresh_session_lock_prevents_reusing_a_rotated_hash_concurrently()
    {
        var connectionString = Environment.GetEnvironmentVariable("OMNISTOCK_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString))
            return;

        var schema = "refresh_session_lock_" + Guid.NewGuid().ToString("N");
        var adminBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        var scopedBuilder = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema };

        await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
        await admin.OpenAsync();
        try
        {
            await using (var createSchema = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin))
                await createSchema.ExecuteNonQueryAsync();

            await using (var setSearchPath = new NpgsqlCommand($"SET search_path TO \"{schema}\"", admin))
                await setSearchPath.ExecuteNonQueryAsync();

            await using (var createTable = new NpgsqlCommand("""
                CREATE TABLE "RefreshSessions" (
                    "Id" uuid PRIMARY KEY,
                    "UserId" integer NOT NULL,
                    "CompanyId" integer NOT NULL,
                    "TokenHash" character varying(64) NOT NULL,
                    "CreatedAt" timestamp with time zone NOT NULL,
                    "ExpiresAt" timestamp with time zone NOT NULL,
                    "LastUsedAt" timestamp with time zone NULL,
                    "RevokedAt" timestamp with time zone NULL,
                    "RememberMe" boolean NOT NULL
                )
                """, admin))
                await createTable.ExecuteNonQueryAsync();

            var originalHash = new string('A', 64);
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO "RefreshSessions"
                    ("Id", "UserId", "CompanyId", "TokenHash", "CreatedAt", "ExpiresAt", "RememberMe")
                VALUES (@id, 10, 7, @hash, @created, @expires, false)
                """, admin))
            {
                insert.Parameters.AddWithValue("id", Guid.NewGuid());
                insert.Parameters.AddWithValue("hash", originalHash);
                insert.Parameters.AddWithValue("created", DateTime.UtcNow);
                insert.Parameters.AddWithValue("expires", DateTime.UtcNow.AddHours(8));
                await insert.ExecuteNonQueryAsync();
            }

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(scopedBuilder.ConnectionString)
                .Options;
            await using var firstContext = new AppDbContext(options);
            await using var secondContext = new AppDbContext(options);
            await using var firstTransaction = await firstContext.Database.BeginTransactionAsync();
            var firstSession = await new PessimisticLockRepository(firstContext)
                .LockRefreshSessionByHashAsync(originalHash);
            Assert.NotNull(firstSession);

            await using var secondTransaction = await secondContext.Database.BeginTransactionAsync();
            var secondLockTask = new PessimisticLockRepository(secondContext)
                .LockRefreshSessionByHashAsync(originalHash);

            await Task.Delay(TimeSpan.FromMilliseconds(200));
            Assert.False(secondLockTask.IsCompleted,
                "La segunda renovación no debe leer el hash mientras la primera mantiene el bloqueo.");

            firstSession.TokenHash = new string('B', 64);
            await firstContext.SaveChangesAsync();
            await firstTransaction.CommitAsync();

            var secondSession = await secondLockTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(secondSession);
            await secondTransaction.CommitAsync();
        }
        finally
        {
            await using var dropSchema = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", admin);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

}
