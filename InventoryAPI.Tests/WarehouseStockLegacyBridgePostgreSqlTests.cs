using System.Reflection;
using InventoryAPI.Migrations;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace InventoryAPI.Tests;

public sealed class WarehouseStockLegacyBridgePostgreSqlTests
{
    [RequiresPostgresFact]
    public async Task Migration_backfills_operational_stock_and_creates_empty_default_warehouses()
    {
        await using var fixture = await WarehouseDatabase.CreateAsync();
        await fixture.SeedAsync("""
            INSERT INTO "Companies" ("Id") VALUES (1);
            INSERT INTO "Inventories" ("Id", "CompanyId", "IsMaster") VALUES
                (10, 1, false), (11, 1, false), (12, 1, true);
            INSERT INTO "Articles" ("Id", "CompanyId", "InventoryId", "Stock") VALUES
                (100, 1, 10, 12.50), (101, 1, 10, 0), (102, 1, 12, 99);
            """);

        await fixture.ApplyMigrationAsync();

        Assert.Equal(2, await fixture.ScalarIntAsync("""SELECT COUNT(*) FROM "Warehouses" WHERE "IsDefault" """));
        Assert.Equal(2, await fixture.ScalarIntAsync("""SELECT COUNT(*) FROM "WarehouseStocks" """));
        Assert.Equal(12.50m, await fixture.ScalarDecimalAsync(
            """SELECT "Quantity" FROM "WarehouseStocks" WHERE "ArticleId" = 100"""));
        Assert.Equal(0m, await fixture.ScalarDecimalAsync(
            """SELECT "Quantity" FROM "WarehouseStocks" WHERE "ArticleId" = 101"""));
        Assert.Equal(0, await fixture.ScalarIntAsync(
            """SELECT COUNT(*) FROM "WarehouseStocks" WHERE "ArticleId" = 102"""));
        Assert.Equal(0, await fixture.ScalarIntAsync(
            """SELECT COUNT(*) FROM "Warehouses" WHERE "InventoryId" = 12"""));
    }

    [RequiresPostgresFact]
    public async Task Trigger_tracks_insert_stock_increase_decrease_and_inventory_reassignment()
    {
        await using var fixture = await WarehouseDatabase.CreateAsync();
        await fixture.SeedAsync("""
            INSERT INTO "Companies" ("Id") VALUES (1);
            INSERT INTO "Inventories" ("Id", "CompanyId", "IsMaster") VALUES
                (10, 1, false), (11, 1, false), (12, 1, true);
            """);
        await fixture.ApplyMigrationAsync();

        await fixture.SeedAsync("""
            INSERT INTO "Articles" ("Id", "CompanyId", "InventoryId", "Stock")
            VALUES (100, 1, 10, 5);
            """);
        Assert.Equal(5m, await fixture.StockAsync(10, 100));

        await fixture.SeedAsync("""UPDATE "Articles" SET "Stock" = 8.5 WHERE "Id" = 100""");
        Assert.Equal(8.5m, await fixture.StockAsync(10, 100));

        await fixture.SeedAsync("""UPDATE "Articles" SET "Stock" = 3 WHERE "Id" = 100""");
        Assert.Equal(3m, await fixture.StockAsync(10, 100));

        await fixture.SeedAsync("""UPDATE "Articles" SET "InventoryId" = 11 WHERE "Id" = 100""");
        Assert.Equal(0m, await fixture.StockAsync(10, 100));
        Assert.Equal(3m, await fixture.StockAsync(11, 100));

        await fixture.SeedAsync("""
            INSERT INTO "Articles" ("Id", "CompanyId", "InventoryId", "Stock")
            VALUES (200, 1, 12, 40);
            UPDATE "Articles" SET "Stock" = 50 WHERE "Id" = 200;
            """);
        Assert.Equal(0, await fixture.ScalarIntAsync(
            """SELECT COUNT(*) FROM "WarehouseStocks" WHERE "ArticleId" = 200"""));
    }

    [RequiresPostgresFact]
    public async Task Migration_aborts_before_creating_warehouses_when_legacy_stock_is_negative()
    {
        await using var fixture = await WarehouseDatabase.CreateAsync();
        await fixture.SeedAsync("""
            INSERT INTO "Companies" ("Id") VALUES (1);
            INSERT INTO "Inventories" ("Id", "CompanyId", "IsMaster") VALUES (10, 1, false);
            INSERT INTO "Articles" ("Id", "CompanyId", "InventoryId", "Stock")
            VALUES (100, 1, 10, -1);
            """);

        var exception = await Assert.ThrowsAsync<PostgresException>(
            () => fixture.ApplyMigrationAsync());

        Assert.Equal("P0001", exception.SqlState);
        Assert.Equal(0, await fixture.ScalarIntAsync("""SELECT COUNT(*) FROM "Warehouses" """));
    }

    [RequiresPostgresFact]
    public async Task Migration_refuses_to_overwrite_existing_warehouse_balances()
    {
        await using var fixture = await WarehouseDatabase.CreateAsync();
        await fixture.SeedAsync("""
            INSERT INTO "Companies" ("Id") VALUES (1);
            INSERT INTO "Inventories" ("Id", "CompanyId", "IsMaster") VALUES (10, 1, false);
            INSERT INTO "Articles" ("Id", "CompanyId", "InventoryId", "Stock")
            VALUES (100, 1, 10, 5);
            INSERT INTO "Warehouses"
                ("Id", "CompanyId", "InventoryId", "Code", "Name", "IsDefault", "IsActive", "CreatedAtUtc", "UpdatedAtUtc")
            VALUES (1, 1, 10, 'MAIN', 'Almacén principal', true, true, NOW(), NOW());
            INSERT INTO "WarehouseStocks"
                ("Id", "CompanyId", "WarehouseId", "ArticleId", "Quantity", "UpdatedAtUtc")
            VALUES (1, 1, 1, 100, 5, NOW());
            """);

        var exception = await Assert.ThrowsAsync<PostgresException>(
            () => fixture.ApplyMigrationAsync());

        Assert.Equal("P0001", exception.SqlState);
        Assert.Equal(1, await fixture.ScalarIntAsync("""SELECT COUNT(*) FROM "WarehouseStocks" """));
    }

    private static string GetMigrationSql(Type migrationType)
    {
        var migration = (Migration)Activator.CreateInstance(migrationType)!;
        var builder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        var up = migrationType.GetMethod(
            "Up",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(up);
        up.Invoke(migration, [builder]);

        return Assert.Single(builder.Operations.OfType<SqlOperation>()).Sql;
    }

    private sealed class WarehouseDatabase : IAsyncDisposable
    {
        private readonly NpgsqlConnection _admin;
        private readonly string _schema;

        private WarehouseDatabase(NpgsqlConnection admin, NpgsqlConnection connection, string schema)
        {
            _admin = admin;
            Connection = connection;
            _schema = schema;
        }

        public NpgsqlConnection Connection { get; }

        public static async Task<WarehouseDatabase> CreateAsync()
        {
            var connectionString = Environment.GetEnvironmentVariable("OMNISTOCK_TEST_POSTGRES");
            Assert.False(string.IsNullOrWhiteSpace(connectionString));

            var schema = "warehouse_bridge_" + Guid.NewGuid().ToString("N");
            var admin = new NpgsqlConnection(connectionString);
            await admin.OpenAsync();

            try
            {
                await using (var create = new NpgsqlCommand($"""CREATE SCHEMA "{schema}" """, admin))
                    await create.ExecuteNonQueryAsync();

                var scopedBuilder = new NpgsqlConnectionStringBuilder(connectionString)
                {
                    SearchPath = schema
                };
                var connection = new NpgsqlConnection(scopedBuilder.ConnectionString);
                await connection.OpenAsync();

                var fixture = new WarehouseDatabase(admin, connection, schema);
                await fixture.CreateTablesAsync();
                return fixture;
            }
            catch
            {
                await using var drop = new NpgsqlCommand($"""DROP SCHEMA IF EXISTS "{schema}" CASCADE""", admin);
                await drop.ExecuteNonQueryAsync();
                await admin.DisposeAsync();
                throw;
            }
        }

        private async Task CreateTablesAsync()
        {
            await ExecuteAsync("""
                CREATE TABLE "Companies" ("Id" integer PRIMARY KEY);
                CREATE TABLE "Inventories" (
                    "Id" integer PRIMARY KEY,
                    "CompanyId" integer NOT NULL REFERENCES "Companies"("Id"),
                    "IsMaster" boolean NOT NULL
                );
                CREATE TABLE "Articles" (
                    "Id" integer PRIMARY KEY,
                    "CompanyId" integer NOT NULL REFERENCES "Companies"("Id"),
                    "InventoryId" integer NOT NULL REFERENCES "Inventories"("Id"),
                    "Stock" numeric(18,2) NOT NULL
                );
                CREATE TABLE "Warehouses" (
                    "Id" integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                    "CompanyId" integer NOT NULL REFERENCES "Companies"("Id"),
                    "InventoryId" integer NOT NULL REFERENCES "Inventories"("Id"),
                    "Code" varchar(32) NOT NULL,
                    "Name" varchar(120) NOT NULL,
                    "Address" varchar(500) NULL,
                    "IsDefault" boolean NOT NULL,
                    "IsActive" boolean NOT NULL,
                    "CreatedAtUtc" timestamptz NOT NULL,
                    "UpdatedAtUtc" timestamptz NOT NULL
                );
                CREATE UNIQUE INDEX "IX_Warehouses_InventoryId_Code"
                    ON "Warehouses" ("InventoryId", "Code");
                CREATE UNIQUE INDEX "IX_Warehouses_InventoryId_IsDefault"
                    ON "Warehouses" ("InventoryId", "IsDefault") WHERE "IsDefault" = true;
                CREATE TABLE "WarehouseStocks" (
                    "Id" integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                    "CompanyId" integer NOT NULL REFERENCES "Companies"("Id"),
                    "WarehouseId" integer NOT NULL REFERENCES "Warehouses"("Id"),
                    "ArticleId" integer NOT NULL REFERENCES "Articles"("Id"),
                    "Quantity" numeric(18,2) NOT NULL CHECK ("Quantity" >= 0),
                    "UpdatedAtUtc" timestamptz NOT NULL
                );
                CREATE UNIQUE INDEX "IX_WarehouseStocks_WarehouseId_ArticleId"
                    ON "WarehouseStocks" ("WarehouseId", "ArticleId");
                """);
        }

        public Task SeedAsync(string sql) => ExecuteAsync(sql);

        public Task ApplyMigrationAsync() => ApplyMigrationsAsync();

        private async Task ApplyMigrationsAsync()
        {
            await ExecuteAsync(GetMigrationSql(typeof(WarehouseStockLegacyBridge)));
            await ExecuteAsync(GetMigrationSql(typeof(WarehouseStockDeltaUpsertFix)));
        }

        public async Task<int> ScalarIntAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, Connection);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        public async Task<decimal> ScalarDecimalAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, Connection);
            return Convert.ToDecimal(await command.ExecuteScalarAsync());
        }

        public async Task<decimal> StockAsync(int inventoryId, int articleId)
        {
            const string sql = """
                SELECT ws."Quantity"
                FROM "WarehouseStocks" ws
                JOIN "Warehouses" w ON w."Id" = ws."WarehouseId"
                WHERE w."InventoryId" = @inventoryId AND ws."ArticleId" = @articleId
                """;
            await using var command = new NpgsqlCommand(sql, Connection);
            command.Parameters.AddWithValue("inventoryId", inventoryId);
            command.Parameters.AddWithValue("articleId", articleId);
            var result = await command.ExecuteScalarAsync();
            Assert.NotNull(result);
            return Convert.ToDecimal(result);
        }

        private async Task ExecuteAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, Connection);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
            await using (var drop = new NpgsqlCommand($"""DROP SCHEMA IF EXISTS "{_schema}" CASCADE""", _admin))
                await drop.ExecuteNonQueryAsync();
            await _admin.DisposeAsync();
        }
    }
}
