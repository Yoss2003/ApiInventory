using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261202040000_CompanySettings")]
public partial class CompanySettingsMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CompanySettings",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                ApplyLateFee = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                LateFeePercentage = table.Column<float>(type: "real", nullable: true),
                GraceDays = table.Column<int>(type: "integer", nullable: true),
                SmtpEmail = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: true),
                SmtpPassword = table.Column<string>(type: "text", nullable: true),
                SmtpApproverEmail = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: true),
                QrBilletera = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CompanySettings", x => x.Id);
                table.ForeignKey(
                    name: "FK_CompanySettings_Companies_CompanyId",
                    column: x => x.CompanyId,
                    principalTable: "Companies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_CompanySettings_CompanyId",
            table: "CompanySettings",
            column: "CompanyId",
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "CompanySettings");
    }
}
