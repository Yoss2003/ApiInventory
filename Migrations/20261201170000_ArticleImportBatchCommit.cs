using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261201170000_ArticleImportBatchCommit")]
public partial class ArticleImportBatchCommit : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "CommittedAtUtc",
            table: "ImportBatches",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CommitResultJson",
            table: "ImportBatches",
            type: "jsonb",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "CommittedAtUtc", table: "ImportBatches");
        migrationBuilder.DropColumn(name: "CommitResultJson", table: "ImportBatches");
    }
}
