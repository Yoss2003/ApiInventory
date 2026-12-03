using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261202190000_CustomerBenefitsEmployeeDirectory")]
public partial class CustomerBenefitsEmployeeDirectory : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "JobPositionName", table: "Employees",
            type: "character varying(120)", maxLength: 120, nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "AreaName", table: "Employees",
            type: "character varying(120)", maxLength: 120, nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "ContractTypeName", table: "Employees",
            type: "character varying(120)", maxLength: 120, nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Segment", table: "Customers",
            type: "character varying(80)", maxLength: 80, nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "CommercialNotes", table: "Customers",
            type: "character varying(2000)", maxLength: 2000, nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "CustomerId", table: "Sales",
            type: "integer", nullable: true);

        migrationBuilder.CreateTable(
            name: "CustomerBenefits",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                CustomerId = table.Column<int>(type: "integer", nullable: false),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                Name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                BenefitType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                Value = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                Conditions = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                ValidFrom = table.Column<DateOnly>(type: "date", nullable: true),
                ValidUntil = table.Column<DateOnly>(type: "date", nullable: true),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CustomerBenefits", x => x.Id);
                table.ForeignKey(
                    name: "FK_CustomerBenefits_Companies_CompanyId",
                    column: x => x.CompanyId,
                    principalTable: "Companies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_CustomerBenefits_Customers_CustomerId",
                    column: x => x.CustomerId,
                    principalTable: "Customers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "SaleCustomerBenefitUsages",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                SaleId = table.Column<int>(type: "integer", nullable: false),
                CustomerId = table.Column<int>(type: "integer", nullable: false),
                CustomerBenefitId = table.Column<int>(type: "integer", nullable: true),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                BenefitNameSnapshot = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                BenefitTypeSnapshot = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                BenefitDescriptionSnapshot = table.Column<string>(type: "text", nullable: true),
                BenefitValueSnapshot = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                DiscountAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                AppliedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SaleCustomerBenefitUsages", x => x.Id);
                table.ForeignKey(
                    name: "FK_SaleCustomerBenefitUsages_CustomerBenefits_CustomerBenefitId",
                    column: x => x.CustomerBenefitId,
                    principalTable: "CustomerBenefits",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_SaleCustomerBenefitUsages_Customers_CustomerId",
                    column: x => x.CustomerId,
                    principalTable: "Customers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_SaleCustomerBenefitUsages_Sales_SaleId",
                    column: x => x.SaleId,
                    principalTable: "Sales",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Sales_CustomerId", table: "Sales", column: "CustomerId");
        migrationBuilder.CreateIndex(
            name: "IX_Sales_CompanyId_CustomerId", table: "Sales",
            columns: new[] { "CompanyId", "CustomerId" });
        migrationBuilder.AddForeignKey(
            name: "FK_Sales_Customers_CustomerId", table: "Sales",
            column: "CustomerId", principalTable: "Customers", principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.CreateIndex(
            name: "IX_CustomerBenefits_CustomerId", table: "CustomerBenefits", column: "CustomerId");
        migrationBuilder.CreateIndex(
            name: "IX_CustomerBenefits_CompanyId_CustomerId_IsActive", table: "CustomerBenefits",
            columns: new[] { "CompanyId", "CustomerId", "IsActive" });

        migrationBuilder.CreateIndex(
            name: "IX_SaleCustomerBenefitUsages_CustomerBenefitId", table: "SaleCustomerBenefitUsages",
            column: "CustomerBenefitId");
        migrationBuilder.CreateIndex(
            name: "IX_SaleCustomerBenefitUsages_CustomerId", table: "SaleCustomerBenefitUsages",
            column: "CustomerId");
        migrationBuilder.CreateIndex(
            name: "IX_SaleCustomerBenefitUsages_SaleId", table: "SaleCustomerBenefitUsages",
            column: "SaleId", unique: true);
        migrationBuilder.CreateIndex(
            name: "IX_SaleCustomerBenefitUsages_CompanyId_CustomerId", table: "SaleCustomerBenefitUsages",
            columns: new[] { "CompanyId", "CustomerId" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(name: "FK_Sales_Customers_CustomerId", table: "Sales");
        migrationBuilder.DropIndex(name: "IX_Sales_CustomerId", table: "Sales");
        migrationBuilder.DropIndex(name: "IX_Sales_CompanyId_CustomerId", table: "Sales");

        migrationBuilder.DropTable(name: "SaleCustomerBenefitUsages");
        migrationBuilder.DropTable(name: "CustomerBenefits");

        migrationBuilder.DropColumn(name: "CustomerId", table: "Sales");
        migrationBuilder.DropColumn(name: "Segment", table: "Customers");
        migrationBuilder.DropColumn(name: "CommercialNotes", table: "Customers");
        migrationBuilder.DropColumn(name: "JobPositionName", table: "Employees");
        migrationBuilder.DropColumn(name: "AreaName", table: "Employees");
        migrationBuilder.DropColumn(name: "ContractTypeName", table: "Employees");
    }
}
