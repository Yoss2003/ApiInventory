using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261202020000_UserPreferences")]
public partial class UserPreferences : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "UserPreferences",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<int>(type: "integer", nullable: false),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                LanguageId = table.Column<int>(type: "integer", nullable: true),
                ThemeId = table.Column<int>(type: "integer", nullable: true),
                NotificationId = table.Column<int>(type: "integer", nullable: true),
                DateFormatId = table.Column<int>(type: "integer", nullable: true),
                TimeZoneId = table.Column<int>(type: "integer", nullable: true),
                ShowThumbnails = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                CompactView = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserPreferences", x => x.Id);
                table.ForeignKey(
                    name: "FK_UserPreferences_Companies_CompanyId",
                    column: x => x.CompanyId,
                    principalTable: "Companies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_UserPreferences_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_UserPreferences_CompanyId_UserId",
            table: "UserPreferences",
            columns: new[] { "CompanyId", "UserId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_UserPreferences_UserId",
            table: "UserPreferences",
            column: "UserId");

        // Solo se trasladan preferencias cuando existe un único perfil legacy
        // para el usuario y la empresa. Perfiles duplicados quedan sin consolidar
        // para no elegir arbitrariamente una configuración potencialmente distinta.
        migrationBuilder.Sql("""
            INSERT INTO "UserPreferences"
                ("UserId", "CompanyId", "LanguageId", "ThemeId", "NotificationId",
                 "DateFormatId", "TimeZoneId", "ShowThumbnails", "CompactView")
            SELECT
                u."Id",
                u."CompanyId",
                CASE WHEN EXISTS (SELECT 1 FROM "Languages" l WHERE l."Id" = p."LanguageId") THEN p."LanguageId" ELSE NULL END,
                CASE WHEN EXISTS (SELECT 1 FROM "Themes" t WHERE t."Id" = p."ThemeId") THEN p."ThemeId" ELSE NULL END,
                CASE WHEN EXISTS (SELECT 1 FROM "Notifications" n WHERE n."Id" = p."NotificationId" AND n."CompanyId" = u."CompanyId") THEN p."NotificationId" ELSE NULL END,
                CASE WHEN EXISTS (SELECT 1 FROM "DateFormats" d WHERE d."Id" = p."DateFormatId") THEN p."DateFormatId" ELSE NULL END,
                CASE WHEN EXISTS (SELECT 1 FROM "TimeZones" z WHERE z."Id" = p."TimeZoneId") THEN p."TimeZoneId" ELSE NULL END,
                TRUE,
                FALSE
            FROM "Users" u
            INNER JOIN "Companies" c ON c."Id" = u."CompanyId"
            INNER JOIN "Profiles" p
                ON p."CompanyId" = u."CompanyId"
               AND lower(btrim(p."Username")) = lower(btrim(u."Username"))
            WHERE u."CompanyId" IS NOT NULL
              AND u."Username" IS NOT NULL
              AND (
                  SELECT COUNT(*)
                  FROM "Profiles" duplicate
                  WHERE duplicate."CompanyId" = u."CompanyId"
                    AND lower(btrim(duplicate."Username")) = lower(btrim(u."Username"))
              ) = 1
            ON CONFLICT ("CompanyId", "UserId") DO NOTHING;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "UserPreferences");
    }
}