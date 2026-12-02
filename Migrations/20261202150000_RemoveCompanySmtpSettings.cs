using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261202150000_RemoveCompanySmtpSettings")]
public partial class RemoveCompanySmtpSettings : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "SmtpEmail", table: "CompanySettings");
        migrationBuilder.DropColumn(name: "SmtpPassword", table: "CompanySettings");
        migrationBuilder.DropColumn(name: "SmtpApproverEmail", table: "CompanySettings");

        migrationBuilder.DropColumn(name: "SmtpEmail", table: "Profiles");
        migrationBuilder.DropColumn(name: "SmtpPassword", table: "Profiles");
        migrationBuilder.DropColumn(name: "SmtpApproverEmail", table: "Profiles");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "SmtpEmail",
            table: "CompanySettings",
            type: "character varying(254)",
            maxLength: 254,
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "SmtpPassword",
            table: "CompanySettings",
            type: "text",
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "SmtpApproverEmail",
            table: "CompanySettings",
            type: "character varying(254)",
            maxLength: 254,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SmtpEmail",
            table: "Profiles",
            type: "text",
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "SmtpPassword",
            table: "Profiles",
            type: "text",
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "SmtpApproverEmail",
            table: "Profiles",
            type: "text",
            nullable: true);
    }
}
