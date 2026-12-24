using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261224140000_SaleDetailLotAllocations")]
public partial class SaleDetailLotAllocations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SaleDetailLotAllocations",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", Npgsql.EntityFrameworkCore.PostgreSQL.Metadata.NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                SaleId = table.Column<int>(type: "integer", nullable: false),
                SaleDetailId = table.Column<int>(type: "integer", nullable: false),
                WarehouseId = table.Column<int>(type: "integer", nullable: false),
                InventoryLotId = table.Column<int>(type: "integer", nullable: false),
                LotCodeSnapshot = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                ManufacturedOnSnapshot = table.Column<DateOnly>(type: "date", nullable: true),
                ExpiresOnSnapshot = table.Column<DateOnly>(type: "date", nullable: true),
                Quantity = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SaleDetailLotAllocations", x => x.Id);
                table.ForeignKey("FK_SaleDetailLotAllocations_Companies_CompanyId", x => x.CompanyId, "Companies", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_SaleDetailLotAllocations_Sales_SaleId", x => x.SaleId, "Sales", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_SaleDetailLotAllocations_SaleDetails_SaleDetailId", x => x.SaleDetailId, "SaleDetails", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_SaleDetailLotAllocations_Warehouses_WarehouseId", x => x.WarehouseId, "Warehouses", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_SaleDetailLotAllocations_InventoryLots_InventoryLotId", x => x.InventoryLotId, "InventoryLots", "Id", onDelete: ReferentialAction.Restrict);
                table.CheckConstraint("CK_SaleDetailLotAllocations_Quantity_Positive", "\"Quantity\" > 0");
            });

        migrationBuilder.CreateIndex("IX_SaleDetailLotAllocations_SaleId", "SaleDetailLotAllocations", "SaleId");
        migrationBuilder.CreateIndex("IX_SaleDetailLotAllocations_CompanyId_SaleId", "SaleDetailLotAllocations", new[] { "CompanyId", "SaleId" });
        migrationBuilder.CreateIndex("IX_SaleDetailLotAllocations_SaleDetailId_InventoryLotId", "SaleDetailLotAllocations", new[] { "SaleDetailId", "InventoryLotId" }, unique: true);
        migrationBuilder.CreateIndex("IX_SaleDetailLotAllocations_InventoryLotId", "SaleDetailLotAllocations", "InventoryLotId");
        migrationBuilder.CreateIndex("IX_SaleDetailLotAllocations_WarehouseId", "SaleDetailLotAllocations", "WarehouseId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "SaleDetailLotAllocations");
    }
}
