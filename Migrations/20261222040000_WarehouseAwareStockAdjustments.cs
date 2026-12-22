using Microsoft.EntityFrameworkCore.Migrations;
#nullable disable
namespace InventoryAPI.Migrations;
public partial class WarehouseAwareStockAdjustments : Migration
{
 protected override void Up(MigrationBuilder migrationBuilder)
 {
  migrationBuilder.AddColumn<int>(name:"WarehouseId",table:"Movements",type:"integer",nullable:true);
  migrationBuilder.Sql("""
  CREATE OR REPLACE FUNCTION sync_article_stock_to_default_warehouse()
  RETURNS trigger LANGUAGE plpgsql AS $function$
  DECLARE target_delta numeric(18,2); target_warehouse_id integer; inventory_is_master boolean; inventory_changed boolean := FALSE;
  BEGIN
   IF current_setting('omnistock.warehouse_stock_managed', TRUE)='on' THEN RETURN NEW; END IF;
   IF TG_OP='UPDATE' THEN
    IF NEW."Stock" IS NOT DISTINCT FROM OLD."Stock" AND NEW."InventoryId" IS NOT DISTINCT FROM OLD."InventoryId" AND NEW."CompanyId" IS NOT DISTINCT FROM OLD."CompanyId" THEN RETURN NEW; END IF;
    inventory_changed:=NEW."InventoryId" IS DISTINCT FROM OLD."InventoryId" OR NEW."CompanyId" IS DISTINCT FROM OLD."CompanyId";
   END IF;
   IF inventory_changed THEN
    IF OLD."InventoryId"<=NEW."InventoryId" THEN PERFORM pg_advisory_xact_lock(191923,OLD."InventoryId"); PERFORM pg_advisory_xact_lock(191923,NEW."InventoryId");
    ELSE PERFORM pg_advisory_xact_lock(191923,NEW."InventoryId"); PERFORM pg_advisory_xact_lock(191923,OLD."InventoryId"); END IF;
    SELECT "IsMaster" INTO inventory_is_master FROM "Inventories" WHERE "Id"=OLD."InventoryId" AND "CompanyId"=OLD."CompanyId";
    IF COALESCE(inventory_is_master,TRUE)=FALSE THEN
     SELECT "Id" INTO target_warehouse_id FROM "Warehouses" WHERE "InventoryId"=OLD."InventoryId" AND "CompanyId"=OLD."CompanyId" AND "IsDefault"=TRUE LIMIT 1;
     IF target_warehouse_id IS NOT NULL THEN UPDATE "WarehouseStocks" SET "Quantity"="Quantity"-OLD."Stock","UpdatedAtUtc"=NOW() WHERE "WarehouseId"=target_warehouse_id AND "ArticleId"=OLD."Id"; END IF;
    END IF;
   ELSE PERFORM pg_advisory_xact_lock(191923,NEW."InventoryId"); END IF;
   SELECT "IsMaster" INTO inventory_is_master FROM "Inventories" WHERE "Id"=NEW."InventoryId" AND "CompanyId"=NEW."CompanyId";
   IF COALESCE(inventory_is_master,TRUE) THEN RETURN NEW; END IF;
   SELECT "Id" INTO target_warehouse_id FROM "Warehouses" WHERE "InventoryId"=NEW."InventoryId" AND "CompanyId"=NEW."CompanyId" AND "IsDefault"=TRUE LIMIT 1;
   IF target_warehouse_id IS NULL THEN
    INSERT INTO "Warehouses" ("CompanyId","InventoryId","Code","Name","Address","IsDefault","IsActive","CreatedAtUtc","UpdatedAtUtc")
    VALUES (NEW."CompanyId",NEW."InventoryId",'MAIN','Almacén principal',NULL,TRUE,TRUE,NOW(),NOW())
    ON CONFLICT ("InventoryId","Code") DO UPDATE SET "IsDefault"=TRUE,"IsActive"=TRUE,"UpdatedAtUtc"=NOW();
    SELECT "Id" INTO target_warehouse_id FROM "Warehouses" WHERE "InventoryId"=NEW."InventoryId" AND "CompanyId"=NEW."CompanyId" AND "IsDefault"=TRUE LIMIT 1;
   END IF;
   IF target_warehouse_id IS NULL THEN RAISE EXCEPTION 'Could not resolve default warehouse for article %',NEW."Id"; END IF;
   IF TG_OP='INSERT' THEN target_delta:=NEW."Stock"; ELSIF inventory_changed THEN target_delta:=NEW."Stock"; ELSE target_delta:=NEW."Stock"-OLD."Stock"; END IF;
   UPDATE "WarehouseStocks" SET "Quantity"="Quantity"+target_delta,"UpdatedAtUtc"=NOW() WHERE "WarehouseId"=target_warehouse_id AND "ArticleId"=NEW."Id";
   IF NOT FOUND THEN
    IF target_delta<0 THEN RAISE EXCEPTION 'Cannot apply negative stock delta for article % without an existing warehouse balance',NEW."Id"; END IF;
    INSERT INTO "WarehouseStocks" ("CompanyId","WarehouseId","ArticleId","Quantity","UpdatedAtUtc") VALUES (NEW."CompanyId",target_warehouse_id,NEW."Id",target_delta,NOW());
   END IF;
   RETURN NEW;
  END; $function$;
  """);
 }
 protected override void Down(MigrationBuilder migrationBuilder) { migrationBuilder.DropColumn(name:"WarehouseId",table:"Movements"); }
}