using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261205020000_RemoveLegacySecurityQuestions")]
public partial class RemoveLegacySecurityQuestions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "SecurityQuestions");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SecurityQuestions",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", Npgsql.EntityFrameworkCore.PostgreSQL.Metadata.NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<int>(type: "integer", nullable: false),
                Username = table.Column<string>(type: "text", nullable: false),
                Question1Id = table.Column<int>(type: "integer", nullable: false),
                Question1 = table.Column<string>(type: "text", nullable: false),
                Answer1 = table.Column<string>(type: "text", nullable: false),
                Question2Id = table.Column<int>(type: "integer", nullable: false),
                Question2 = table.Column<string>(type: "text", nullable: false),
                Answer2 = table.Column<string>(type: "text", nullable: false),
                Question3Id = table.Column<int>(type: "integer", nullable: false),
                Question3 = table.Column<string>(type: "text", nullable: false),
                Answer3 = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SecurityQuestions", x => x.Id);
            });
    }
}
