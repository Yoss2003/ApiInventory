using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

public partial class AddAccountingPublicationDate : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "AccountingDate",
            table: "ExchangeRates",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.Sql("UPDATE \"ExchangeRates\" SET \"AccountingDate\" = \"Date\" WHERE \"AccountingPrice\" IS NOT NULL AND \"AccountingDate\" IS NULL;");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AccountingDate",
            table: "ExchangeRates");
    }
}
