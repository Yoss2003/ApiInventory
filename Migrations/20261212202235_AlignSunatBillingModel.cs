using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryAPI.Migrations
{
    /// <inheritdoc />
    public partial class AlignSunatBillingModel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_SunatDailySummaryDocuments_CompanyId",
                table: "SunatDailySummaryDocuments",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_SunatDailySummaryDocuments_ElectronicDocumentId",
                table: "SunatDailySummaryDocuments",
                column: "ElectronicDocumentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SunatDailySummaryDocuments_CompanyId",
                table: "SunatDailySummaryDocuments");

            migrationBuilder.DropIndex(
                name: "IX_SunatDailySummaryDocuments_ElectronicDocumentId",
                table: "SunatDailySummaryDocuments");

        }
    }
}

