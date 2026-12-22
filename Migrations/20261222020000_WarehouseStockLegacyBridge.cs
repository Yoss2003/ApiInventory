using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

/// <summary>
/// Bridges legacy Article.Stock writes into the default physical warehouse.
/// Existing quantities are migrated once; legacy write paths remain compatible
/// until they are replaced by the warehouse-aware stock application service.
/// </summary>
[DbContext(typeof(AppDbContext))]
[Migration("20261222020000_WarehouseStockLegacyBridge")]
public partial class WarehouseStockLegacyBridge : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
        DO $$
        BEGIN
            IF EXISTS (
                SELECT 1
                FROM "Articles" a
                JOIN "Inventories" i ON i."Id" = a."InventoryId"
                WHERE NOT i."IsMaster" AND a."Stock" < 0
            ) THEN
                RAISE EXCEPTION 'Warehouse stock migration aborted: a non-master article has negative legacy stock.';
            END IF;

            IF EXISTS (SELECT 1 FROM "WarehouseStocks") THEN
                RAISE EXCEPTION 'Warehouse stock migration aborted: warehouse balances already exist; reconcile them before applying this bridge.';
            END IF;
        END $$;

        INSERT INTO "Warehouses"
            ("CompanyId", "InventoryId", "Code", "Name", "Address", "IsDefault", "IsActive", "CreatedAtUtc", "UpdatedAtUtc")
        SELECT i."CompanyId", i."Id", 'MAIN', 'Almacén principal', NULL, TRUE, TRUE, NOW(), NOW()
        FROM "Inventories" i
        WHERE NOT i."IsMaster"
          AND NOT EXISTS (
              SELECT 1 FROM "Warehouses" w
              WHERE w."CompanyId" = i."CompanyId"
                AND w."InventoryId" = i."Id"
                AND w."IsDefault" = TRUE
          )
        ON CONFLICT ("InventoryId", "Code") DO UPDATE SET "IsDefault" = TRUE, "IsActive" = TRUE, "UpdatedAtUtc" = NOW();

        INSERT INTO "WarehouseStocks"
            ("CompanyId", "WarehouseId", "ArticleId", "Quantity", "UpdatedAtUtc")
        SELECT a."CompanyId", w."Id", a."Id", a."Stock", NOW()
        FROM "Articles" a
        JOIN "Inventories" i ON i."Id" = a."InventoryId" AND i."CompanyId" = a."CompanyId"
        JOIN "Warehouses" w ON w."InventoryId" = a."InventoryId"
            AND w."CompanyId" = a."CompanyId" AND w."IsDefault" = TRUE
        WHERE NOT i."IsMaster";

        CREATE OR REPLACE FUNCTION sync_article_stock_to_default_warehouse()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $function$
        DECLARE
            target_delta numeric(18,2);
            target_warehouse_id integer;
            inventory_is_master boolean;
        BEGIN
            IF TG_OP = 'UPDATE' THEN
                IF NEW."Stock" IS NOT DISTINCT FROM OLD."Stock"
                   AND NEW."InventoryId" IS NOT DISTINCT FROM OLD."InventoryId"
                   AND NEW."CompanyId" IS NOT DISTINCT FROM OLD."CompanyId" THEN
                    RETURN NEW;
                END IF;
            END IF;

            IF TG_OP = 'UPDATE'
               AND (NEW."InventoryId" IS DISTINCT FROM OLD."InventoryId"
                    OR NEW."CompanyId" IS DISTINCT FROM OLD."CompanyId") THEN
                SELECT "IsMaster" INTO inventory_is_master
                FROM "Inventories"
                WHERE "Id" = OLD."InventoryId" AND "CompanyId" = OLD."CompanyId";

                IF COALESCE(inventory_is_master, TRUE) = FALSE THEN
                    PERFORM pg_advisory_xact_lock(191923, OLD."InventoryId");
                    SELECT "Id" INTO target_warehouse_id
                    FROM "Warehouses"
                    WHERE "InventoryId" = OLD."InventoryId"
                      AND "CompanyId" = OLD."CompanyId" AND "IsDefault" = TRUE
                    LIMIT 1;

                    IF target_warehouse_id IS NOT NULL THEN
                        UPDATE "WarehouseStocks"
                        SET "Quantity" = "Quantity" - OLD."Stock", "UpdatedAtUtc" = NOW()
                        WHERE "WarehouseId" = target_warehouse_id AND "ArticleId" = OLD."Id";
                    END IF;
                END IF;
            END IF;

            SELECT "IsMaster" INTO inventory_is_master
            FROM "Inventories"
            WHERE "Id" = NEW."InventoryId" AND "CompanyId" = NEW."CompanyId";

            IF COALESCE(inventory_is_master, TRUE) THEN
                RETURN NEW;
            END IF;

            PERFORM pg_advisory_xact_lock(191923, NEW."InventoryId");

            SELECT "Id" INTO target_warehouse_id
            FROM "Warehouses"
            WHERE "InventoryId" = NEW."InventoryId"
              AND "CompanyId" = NEW."CompanyId" AND "IsDefault" = TRUE
            LIMIT 1;

            IF target_warehouse_id IS NULL THEN
                INSERT INTO "Warehouses"
                    ("CompanyId", "InventoryId", "Code", "Name", "Address", "IsDefault", "IsActive", "CreatedAtUtc", "UpdatedAtUtc")
                VALUES
                    (NEW."CompanyId", NEW."InventoryId", 'MAIN', 'Almacén principal', NULL, TRUE, TRUE, NOW(), NOW())
                ON CONFLICT ("InventoryId", "Code") DO UPDATE SET "IsDefault" = TRUE, "IsActive" = TRUE, "UpdatedAtUtc" = NOW();

                SELECT "Id" INTO target_warehouse_id
                FROM "Warehouses"
                WHERE "InventoryId" = NEW."InventoryId"
                  AND "CompanyId" = NEW."CompanyId" AND "IsDefault" = TRUE
                LIMIT 1;
            END IF;

            IF target_warehouse_id IS NULL THEN
                RAISE EXCEPTION 'Could not resolve default warehouse for article %', NEW."Id";
            END IF;

            IF TG_OP = 'INSERT' THEN
                target_delta := NEW."Stock";
            ELSIF NEW."InventoryId" IS DISTINCT FROM OLD."InventoryId"
               OR NEW."CompanyId" IS DISTINCT FROM OLD."CompanyId" THEN
                target_delta := NEW."Stock";
            ELSE
                target_delta := NEW."Stock" - OLD."Stock";
            END IF;

            INSERT INTO "WarehouseStocks"
                ("CompanyId", "WarehouseId", "ArticleId", "Quantity", "UpdatedAtUtc")
            VALUES
                (NEW."CompanyId", target_warehouse_id, NEW."Id", target_delta, NOW())
            ON CONFLICT ("WarehouseId", "ArticleId")
            DO UPDATE SET
                "Quantity" = "WarehouseStocks"."Quantity" + EXCLUDED."Quantity",
                "UpdatedAtUtc" = NOW();

            RETURN NEW;
        END;
        $function$;

        CREATE TRIGGER "TR_Articles_SyncDefaultWarehouseStock"
        AFTER INSERT OR UPDATE OF "Stock", "InventoryId", "CompanyId"
        ON "Articles"
        FOR EACH ROW
        EXECUTE FUNCTION sync_article_stock_to_default_warehouse();
        """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
        DROP TRIGGER IF EXISTS "TR_Articles_SyncDefaultWarehouseStock" ON "Articles";
        DROP FUNCTION IF EXISTS sync_article_stock_to_default_warehouse();
        """);
    }
}
