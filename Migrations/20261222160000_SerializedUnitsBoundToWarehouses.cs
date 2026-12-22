using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

public partial class SerializedUnitsBoundToWarehouses : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "WarehouseId",
            table: "ArticleDetails",
            type: "integer",
            nullable: true);

        migrationBuilder.Sql("""
            UPDATE "ArticleDetails" AS detail
            SET "WarehouseId" = COALESCE(
                (
                    SELECT reservation."WarehouseId"
                    FROM "InventoryReservations" AS reservation
                    WHERE reservation."ArticleDetailId" = detail."Id"
                      AND reservation."CompanyId" = article."CompanyId"
                      AND reservation."Status" = 'Active'
                    LIMIT 1
                ),
                (
                    SELECT warehouse."Id"
                    FROM "Warehouses" AS warehouse
                    WHERE warehouse."InventoryId" = article."InventoryId"
                      AND warehouse."CompanyId" = article."CompanyId"
                      AND warehouse."IsDefault" = TRUE
                      AND warehouse."IsActive" = TRUE
                    LIMIT 1
                )
            )
            FROM "Articles" AS article
            INNER JOIN "Inventories" AS inventory
                ON inventory."Id" = article."InventoryId" AND inventory."CompanyId" = article."CompanyId"
            WHERE detail."ArticleId" = article."Id"
              AND inventory."IsMaster" = FALSE
              AND detail."IsActive" = TRUE
              AND NOT EXISTS (
                  SELECT 1 FROM "ArticleUnitOperations" AS operation
                  WHERE operation."ArticleDetailId" = detail."Id" AND operation."CompanyId" = article."CompanyId"
                    AND operation."IsReversed" = FALSE
              )
              AND EXISTS (
                  SELECT 1 FROM "Warehouses" AS warehouse
                  WHERE warehouse."InventoryId" = article."InventoryId"
                    AND warehouse."CompanyId" = article."CompanyId"
                    AND warehouse."IsDefault" = TRUE AND warehouse."IsActive" = TRUE
              );
            """);

        migrationBuilder.CreateIndex(
            name: "IX_ArticleDetails_WarehouseId",
            table: "ArticleDetails",
            column: "WarehouseId");

        migrationBuilder.AddForeignKey(
            name: "FK_ArticleDetails_Warehouses_WarehouseId",
            table: "ArticleDetails",
            column: "WarehouseId",
            principalTable: "Warehouses",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(name: "FK_ArticleDetails_Warehouses_WarehouseId", table: "ArticleDetails");
        migrationBuilder.DropIndex(name: "IX_ArticleDetails_WarehouseId", table: "ArticleDetails");
        migrationBuilder.DropColumn(name: "WarehouseId", table: "ArticleDetails");
    }
}
