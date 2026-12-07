using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261207120000_AddAccountingExchangeRate")]
public partial class AddAccountingExchangeRate : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<decimal>(
            name: "BuyPrice",
            table: "ExchangeRates",
            type: "numeric(18,4)",
            nullable: true,
            oldClrType: typeof(decimal),
            oldType: "numeric(18,4)");

        migrationBuilder.AlterColumn<decimal>(
            name: "SellPrice",
            table: "ExchangeRates",
            type: "numeric(18,4)",
            nullable: true,
            oldClrType: typeof(decimal),
            oldType: "numeric(18,4)");

        migrationBuilder.AddColumn<decimal>(
            name: "AccountingPrice",
            table: "ExchangeRates",
            type: "numeric(18,4)",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "AccountingPrice", table: "ExchangeRates");

        migrationBuilder.AlterColumn<decimal>(
            name: "BuyPrice",
            table: "ExchangeRates",
            type: "numeric(18,4)",
            nullable: false,
            defaultValue: 0m,
            oldClrType: typeof(decimal),
            oldType: "numeric(18,4)",
            oldNullable: true);

        migrationBuilder.AlterColumn<decimal>(
            name: "SellPrice",
            table: "ExchangeRates",
            type: "numeric(18,4)",
            nullable: false,
            defaultValue: 0m,
            oldClrType: typeof(decimal),
            oldType: "numeric(18,4)",
            oldNullable: true);
    }
}
