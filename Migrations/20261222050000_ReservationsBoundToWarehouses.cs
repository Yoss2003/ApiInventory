using Microsoft.EntityFrameworkCore.Migrations;
#nullable disable
namespace InventoryAPI.Migrations;
public partial class ReservationsBoundToWarehouses : Migration
{
 protected override void Up(MigrationBuilder migrationBuilder)
 {
  migrationBuilder.AddColumn<int>(name:"WarehouseId",table:"InventoryReservations",type:"integer",nullable:true);
  migrationBuilder.Sql("""
   UPDATE "InventoryReservations" AS reservation
   SET "WarehouseId" = warehouse."Id"
   FROM "Articles" AS article
   INNER JOIN "Inventories" AS inventory ON inventory."Id"=article."InventoryId" AND inventory."CompanyId"=article."CompanyId"
   INNER JOIN "Warehouses" AS warehouse ON warehouse."InventoryId"=article."InventoryId" AND warehouse."CompanyId"=article."CompanyId" AND warehouse."IsDefault"=TRUE AND warehouse."IsActive"=TRUE
   WHERE reservation."ArticleId"=article."Id" AND reservation."CompanyId"=article."CompanyId"
     AND reservation."Status"='Active' AND inventory."IsMaster"=FALSE;
   DO $$
   BEGIN
    IF EXISTS (
     SELECT 1 FROM "InventoryReservations" reservation
     INNER JOIN "Articles" article ON article."Id"=reservation."ArticleId" AND article."CompanyId"=reservation."CompanyId"
     INNER JOIN "Inventories" inventory ON inventory."Id"=article."InventoryId" AND inventory."CompanyId"=article."CompanyId"
     WHERE reservation."Status"='Active' AND inventory."IsMaster"=FALSE AND reservation."WarehouseId" IS NULL
    ) THEN RAISE EXCEPTION 'Active payment reservations could not be assigned to an active default warehouse.'; END IF;

    IF EXISTS (
     SELECT 1
     FROM "InventoryReservations" reservation
     LEFT JOIN "WarehouseStocks" warehouse_stock
       ON warehouse_stock."WarehouseId" = reservation."WarehouseId"
      AND warehouse_stock."ArticleId" = reservation."ArticleId"
      AND warehouse_stock."CompanyId" = reservation."CompanyId"
     WHERE reservation."Status" = 'Active'
       AND reservation."WarehouseId" IS NOT NULL
     GROUP BY reservation."WarehouseId", reservation."ArticleId", reservation."CompanyId", warehouse_stock."Quantity"
     HAVING SUM(reservation."Quantity") > COALESCE(warehouse_stock."Quantity", 0)
    ) THEN RAISE EXCEPTION 'Active payment reservations exceed the stock available in their assigned default warehouse; reconcile before migrating.'; END IF;
   END $$;
   """);
  migrationBuilder.CreateIndex(name:"IX_InventoryReservations_WarehouseId_Status",table:"InventoryReservations",columns:new[] {"WarehouseId","Status"});
  migrationBuilder.AddForeignKey(name:"FK_InventoryReservations_Warehouses_WarehouseId",table:"InventoryReservations",column:"WarehouseId",principalTable:"Warehouses",principalColumn:"Id",onDelete:ReferentialAction.Restrict);
 }
 protected override void Down(MigrationBuilder migrationBuilder)
 {
  migrationBuilder.DropForeignKey(name:"FK_InventoryReservations_Warehouses_WarehouseId",table:"InventoryReservations");
  migrationBuilder.DropIndex(name:"IX_InventoryReservations_WarehouseId_Status",table:"InventoryReservations");
  migrationBuilder.DropColumn(name:"WarehouseId",table:"InventoryReservations");
 }
}