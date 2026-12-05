using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261205230000_CompanyScopedTwoFactor")]
public partial class CompanyScopedTwoFactor : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "UserTwoFactorSettings",
            columns: table => new
            {
                UserId = table.Column<int>(type: "integer", nullable: false),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                Secret = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserTwoFactorSettings", x => new { x.UserId, x.CompanyId });
                table.ForeignKey(
                    name: "FK_UserTwoFactorSettings_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_UserTwoFactorSettings_Companies_CompanyId",
                    column: x => x.CompanyId,
                    principalTable: "Companies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_UserTwoFactorSettings_CompanyId",
            table: "UserTwoFactorSettings",
            column: "CompanyId");

        // Transfer only configurations already associated with a concrete company.
        // A former global developer secret cannot be safely assigned to every company.
        migrationBuilder.Sql("""
            INSERT INTO "UserTwoFactorSettings"
                ("UserId", "CompanyId", "Secret", "IsEnabled", "UpdatedAtUtc")
            SELECT "Id", "CompanyId", "TwoFactorSecret", "IsTwoFactorEnabled", CURRENT_TIMESTAMP
            FROM "Users"
            WHERE "CompanyId" IS NOT NULL
              AND NULLIF(BTRIM("TwoFactorSecret"), '') IS NOT NULL
            ON CONFLICT ("UserId", "CompanyId") DO NOTHING;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "UserTwoFactorSettings");
    }
}
