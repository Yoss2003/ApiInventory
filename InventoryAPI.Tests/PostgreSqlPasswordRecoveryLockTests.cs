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
}
