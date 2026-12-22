using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Metadata;

namespace InventoryAPI.Tests;

public sealed class MigrationSnapshotTests
{
    [Fact]
    public void Latest_migration_target_model_matches_current_design_model()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=omni_stock_migration_target;Username=postgres;Password=postgres")
            .Options;

        using var context = new AppDbContext(options);
        var migrationsAssembly = context.GetService<IMigrationsAssembly>();
        var modelDiffer = context.GetService<IMigrationsModelDiffer>();
        var latestMigration = migrationsAssembly.Migrations.Last();

        Assert.Equal("20261222160000_SerializedUnitsBoundToWarehouses", latestMigration.Key);

        var migration = migrationsAssembly.CreateMigration(
            latestMigration.Value,
            context.Database.ProviderName!);
        var initializedTargetModel = context.GetService<IModelRuntimeInitializer>()
            .Initialize(migration.TargetModel);
        var currentDesignModel = context.GetService<IDesignTimeModel>().Model;

        var differences = modelDiffer.GetDifferences(
            initializedTargetModel.GetRelationalModel(),
            currentDesignModel.GetRelationalModel());

        Assert.Empty(differences);
    }

    [Fact]
    public void Current_model_matches_the_latest_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=omni_stock_model_snapshot;Username=postgres;Password=postgres")
            .Options;

        using var context = new AppDbContext(options);
        var hasPendingChanges = context.Database.HasPendingModelChanges();

        if (!hasPendingChanges)
        {
            Assert.False(hasPendingChanges);
            return;
        }

        var migrationsAssembly = context.GetService<IMigrationsAssembly>();
        var modelDiffer = context.GetService<IMigrationsModelDiffer>();
        var snapshotModel = migrationsAssembly.ModelSnapshot?.Model;

        Assert.NotNull(snapshotModel);

        var currentDesignModel = context.GetService<IDesignTimeModel>().Model;
        var differences = modelDiffer.GetDifferences(
            snapshotModel.GetRelationalModel(),
            currentDesignModel.GetRelationalModel());

        var description = differences.Select(operation =>
        {
            var properties = operation.GetType()
                .GetProperties()
                .Where(property =>
                    property.PropertyType == typeof(string) ||
                    property.PropertyType == typeof(bool) ||
                    property.PropertyType == typeof(int))
                .Select(property => $"{property.Name}={property.GetValue(operation) ?? "null"}");

            return $"{operation.GetType().Name}: {string.Join(", ", properties)}";
        });

        Assert.False(hasPendingChanges, string.Join(Environment.NewLine, description));
    }
}
