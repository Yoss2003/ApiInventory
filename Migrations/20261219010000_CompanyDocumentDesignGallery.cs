using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261219010000_CompanyDocumentDesignGallery")]
public partial class CompanyDocumentDesignGallery : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CompanyDocumentDesigns",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false).Annotation("Npgsql:ValueGenerationStrategy", Npgsql.EntityFrameworkCore.PostgreSQL.Metadata.NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                InvoiceTemplateJson = table.Column<string>(type: "jsonb", nullable: false),
                ReceiptTemplateJson = table.Column<string>(type: "jsonb", nullable: false),
                IsActiveForInvoice = table.Column<bool>(type: "boolean", nullable: false),
                IsActiveForReceipt = table.Column<bool>(type: "boolean", nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CompanyDocumentDesigns", x => x.Id);
                table.ForeignKey("FK_CompanyDocumentDesigns_Companies_CompanyId", x => x.CompanyId, "Companies", "Id", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex("IX_CompanyDocumentDesigns_CompanyId", "CompanyDocumentDesigns", "CompanyId");
        migrationBuilder.CreateIndex("IX_CompanyDocumentDesigns_CompanyId_IsActiveForInvoice", "CompanyDocumentDesigns", new[] { "CompanyId", "IsActiveForInvoice" }, unique: true, filter: "\"IsActiveForInvoice\" = true");
        migrationBuilder.CreateIndex("IX_CompanyDocumentDesigns_CompanyId_IsActiveForReceipt", "CompanyDocumentDesigns", new[] { "CompanyId", "IsActiveForReceipt" }, unique: true, filter: "\"IsActiveForReceipt\" = true");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("CompanyDocumentDesigns");
    }
}