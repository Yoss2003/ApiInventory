using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
namespace InventoryAPI.Migrations;
[DbContext(typeof(AppDbContext))]
[Migration("20261218190000_AddDocumentPrintTemplates")]
public sealed partial class AddDocumentPrintTemplates : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(name:"DocumentPrintTemplates", columns:table=>new
        {
            Id=table.Column<int>(type:"integer",nullable:false).Annotation("Npgsql:ValueGenerationStrategy",NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
            CompanyId=table.Column<int>(type:"integer",nullable:false),
            DocumentType=table.Column<string>(type:"character varying(2)",maxLength:2,nullable:false),
            TemplateJson=table.Column<string>(type:"jsonb",nullable:false),
            Version=table.Column<int>(type:"integer",nullable:false),
            UpdatedAtUtc=table.Column<DateTime>(type:"timestamp with time zone",nullable:false)
        }, constraints:table=>{
            table.PrimaryKey("PK_DocumentPrintTemplates",x=>x.Id);
            table.ForeignKey("FK_DocumentPrintTemplates_Companies_CompanyId",x=>x.CompanyId,"Companies","Id",onDelete:ReferentialAction.Restrict);
        });
        migrationBuilder.CreateIndex(name:"IX_DocumentPrintTemplates_CompanyId_DocumentType",table:"DocumentPrintTemplates",columns:new[]{"CompanyId","DocumentType"},unique:true);
    }
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name:"DocumentPrintTemplates");
}