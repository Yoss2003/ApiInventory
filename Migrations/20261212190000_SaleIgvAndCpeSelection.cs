using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations
{
    [DbContext(typeof(AppDbContext))]
    [Migration("20261212190000_SaleIgvAndCpeSelection")]
    public partial class SaleIgvAndCpeSelection : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CpeType", table: "Sales", type: "character varying(2)", maxLength: 2, nullable: true);
            migrationBuilder.AddColumn<string>(
                name: "BuyerDocumentType", table: "Sales", type: "character varying(2)", maxLength: 2, nullable: true);
            migrationBuilder.AddColumn<string>(
                name: "BuyerDocumentNumber", table: "Sales", type: "character varying(20)", maxLength: 20, nullable: true);
            migrationBuilder.AddColumn<string>(
                name: "BuyerAddress", table: "Sales", type: "character varying(500)", maxLength: 500, nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "IgvRate", table: "SaleDetails", type: "numeric(5,2)", nullable: false, defaultValue: 0m);
            migrationBuilder.AddColumn<decimal>(
                name: "IgvAmount", table: "SaleDetails", type: "numeric(18,2)", nullable: false, defaultValue: 0m);
            migrationBuilder.AddColumn<decimal>(
                name: "TotalWithTax", table: "SaleDetails", type: "numeric(18,2)", nullable: false, defaultValue: 0m);
            migrationBuilder.AddColumn<string>(
                name: "ArticleNameSnapshot", table: "SaleDetails", type: "character varying(250)", maxLength: 250, nullable: true);
            migrationBuilder.AddColumn<string>(
                name: "ArticleCodeSnapshot", table: "SaleDetails", type: "character varying(100)", maxLength: 100, nullable: true);
            migrationBuilder.AddColumn<string>(
                name: "MeasurementUnitSnapshot", table: "SaleDetails", type: "character varying(50)", maxLength: 50, nullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "IgvRate", table: "SaleDetails", type: "numeric(5,2)", nullable: false,
                oldClrType: typeof(decimal), oldType: "numeric(5,2)", oldDefaultValue: 0m);
            migrationBuilder.AlterColumn<decimal>(
                name: "IgvAmount", table: "SaleDetails", type: "numeric(18,2)", nullable: false,
                oldClrType: typeof(decimal), oldType: "numeric(18,2)", oldDefaultValue: 0m);
            migrationBuilder.AlterColumn<decimal>(
                name: "TotalWithTax", table: "SaleDetails", type: "numeric(18,2)", nullable: false,
                oldClrType: typeof(decimal), oldType: "numeric(18,2)", oldDefaultValue: 0m);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "CpeType", table: "Sales");
            migrationBuilder.DropColumn(name: "BuyerDocumentType", table: "Sales");
            migrationBuilder.DropColumn(name: "BuyerDocumentNumber", table: "Sales");
            migrationBuilder.DropColumn(name: "BuyerAddress", table: "Sales");
            migrationBuilder.DropColumn(name: "IgvRate", table: "SaleDetails");
            migrationBuilder.DropColumn(name: "IgvAmount", table: "SaleDetails");
            migrationBuilder.DropColumn(name: "TotalWithTax", table: "SaleDetails");
            migrationBuilder.DropColumn(name: "ArticleNameSnapshot", table: "SaleDetails");
            migrationBuilder.DropColumn(name: "ArticleCodeSnapshot", table: "SaleDetails");
            migrationBuilder.DropColumn(name: "MeasurementUnitSnapshot", table: "SaleDetails");
        }
    }
}