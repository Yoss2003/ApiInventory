using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261202050000_MoveRegionalSettingsToCompany")]
public partial class MoveRegionalSettingsToCompany : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "DateFormatId",
            table: "CompanySettings",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "TimeZoneId",
            table: "CompanySettings",
            type: "integer",
            nullable: true);

        // Si ya existe una configuración empresarial y hay un único perfil legacy,
        // conserva sus valores regionales. Nunca se elige un perfil arbitrario.
        migrationBuilder.Sql("""
            UPDATE "CompanySettings" AS settings
            SET
                "DateFormatId" = COALESCE(settings."DateFormatId", profile."DateFormatId"),
                "TimeZoneId" = COALESCE(settings."TimeZoneId", profile."TimeZoneId")
            FROM "Profiles" AS profile
            WHERE profile."CompanyId" = settings."CompanyId"
              AND (
                  SELECT COUNT(*)
                  FROM "Profiles" AS candidate
                  WHERE candidate."CompanyId" = settings."CompanyId"
              ) = 1;
            """);

        migrationBuilder.DropColumn(
            name: "DateFormatId",
            table: "UserPreferences");

        migrationBuilder.DropColumn(
            name: "TimeZoneId",
            table: "UserPreferences");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "DateFormatId",
            table: "UserPreferences",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "TimeZoneId",
            table: "UserPreferences",
            type: "integer",
            nullable: true);

        // Al revertir, el valor empresarial se replica a los usuarios de la empresa.
        migrationBuilder.Sql("""
            UPDATE "UserPreferences" AS preferences
            SET
                "DateFormatId" = settings."DateFormatId",
                "TimeZoneId" = settings."TimeZoneId"
            FROM "CompanySettings" AS settings
            WHERE settings."CompanyId" = preferences."CompanyId";
            """);

        // Para los valores todavía heredados, restaura el dato del perfil propio.
        migrationBuilder.Sql("""
            UPDATE "UserPreferences" AS preferences
            SET
                "DateFormatId" = COALESCE(preferences."DateFormatId", profile."DateFormatId"),
                "TimeZoneId" = COALESCE(preferences."TimeZoneId", profile."TimeZoneId")
            FROM "Users" AS users
            INNER JOIN "Profiles" AS profile
                ON profile."CompanyId" = users."CompanyId"
               AND LOWER(BTRIM(profile."Username")) = LOWER(BTRIM(users."Username"))
            WHERE preferences."UserId" = users."Id"
              AND preferences."CompanyId" = users."CompanyId"
              AND (
                  SELECT COUNT(*)
                  FROM "Profiles" AS candidate
                  WHERE candidate."CompanyId" = users."CompanyId"
                    AND LOWER(BTRIM(candidate."Username")) = LOWER(BTRIM(users."Username"))
              ) = 1;
            """);

        migrationBuilder.DropColumn(
            name: "DateFormatId",
            table: "CompanySettings");

        migrationBuilder.DropColumn(
            name: "TimeZoneId",
            table: "CompanySettings");
    }
}
