using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261201160000_ArticleImportBatches")]
public partial class ArticleImportBatches : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ImportBatches",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Module = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                SchemaVersion = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                OriginalFileName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                FileHashSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                InventoryId = table.Column<int>(type: "integer", nullable: false),
                UserId = table.Column<int>(type: "integer", nullable: false),
                TotalArticleRows = table.Column<int>(type: "integer", nullable: false),
                TotalSeriesRows = table.Column<int>(type: "integer", nullable: false),
                ReadyRows = table.Column<int>(type: "integer", nullable: false),
                ReviewRows = table.Column<int>(type: "integer", nullable: false),
                BlockedRows = table.Column<int>(type: "integer", nullable: false),
                InvalidRows = table.Column<int>(type: "integer", nullable: false),
                NormalizedDataJson = table.Column<string>(type: "jsonb", nullable: false),
                PreviewJson = table.Column<string>(type: "jsonb", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CancelledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_ImportBatches", x => x.Id));

        migrationBuilder.CreateIndex(
            name: "IX_ImportBatches_ExpiresAtUtc",
            table: "ImportBatches",
            column: "ExpiresAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_ImportBatches_CompanyId_InventoryId_UserId_CreatedAtUtc",
            table: "ImportBatches",
            columns: new[] { "CompanyId", "InventoryId", "UserId", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_ImportBatches_CompanyId_InventoryId_UserId_FileHashSha256",
            table: "ImportBatches",
            columns: new[] { "CompanyId", "InventoryId", "UserId", "FileHashSha256" });
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "ImportBatches");
}
