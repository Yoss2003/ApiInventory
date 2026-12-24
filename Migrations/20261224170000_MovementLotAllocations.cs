using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261224170000_MovementLotAllocations")]
public partial class MovementLotAllocations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "MovementLotAllocations",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", Npgsql.EntityFrameworkCore.PostgreSQL.Metadata.NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                MovementId = table.Column<int>(type: "integer", nullable: false),
                WarehouseId = table.Column<int>(type: "integer", nullable: false),
                InventoryLotId = table.Column<int>(type: "integer", nullable: false),
                LotCodeSnapshot = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                ManufacturedOnSnapshot = table.Column<DateOnly>(type: "date", nullable: true),
                ExpiresOnSnapshot = table.Column<DateOnly>(type: "date", nullable: true),
                Quantity = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                Effect = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MovementLotAllocations", x => x.Id);
                table.ForeignKey("FK_MovementLotAllocations_Companies_CompanyId", x => x.CompanyId, "Companies", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_MovementLotAllocations_Movements_MovementId", x => x.MovementId, "Movements", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_MovementLotAllocations_Warehouses_WarehouseId", x => x.WarehouseId, "Warehouses", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_MovementLotAllocations_InventoryLots_InventoryLotId", x => x.InventoryLotId, "InventoryLots", "Id", onDelete: ReferentialAction.Restrict);
                table.CheckConstraint("CK_MovementLotAllocations_Quantity_Positive", "\"Quantity\" > 0");
                table.CheckConstraint("CK_MovementLotAllocations_Effect_Valid", "\"Effect\" IN ('Receipt', 'Issue', 'Restore', 'ReceiptReversal')");
            });

        migrationBuilder.CreateIndex("IX_MovementLotAllocations_MovementId_InventoryLotId_Effect", "MovementLotAllocations", new[] { "MovementId", "InventoryLotId", "Effect" }, unique: true);
        migrationBuilder.CreateIndex("IX_MovementLotAllocations_CompanyId_MovementId", "MovementLotAllocations", new[] { "CompanyId", "MovementId" });
        migrationBuilder.CreateIndex("IX_MovementLotAllocations_InventoryLotId", "MovementLotAllocations", "InventoryLotId");
        migrationBuilder.CreateIndex("IX_MovementLotAllocations_WarehouseId", "MovementLotAllocations", "WarehouseId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "MovementLotAllocations");
    }
}
