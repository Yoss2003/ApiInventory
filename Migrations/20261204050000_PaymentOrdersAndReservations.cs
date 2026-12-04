using InventoryAPI.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace InventoryAPI.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261204050000_PaymentOrdersAndReservations")]
public partial class PaymentOrdersAndReservations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CompanyPaymentAccounts",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                ProviderCode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Environment = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                MerchantCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                ProtectedCredentials = table.Column<string>(type: "text", nullable: false),
                Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CompanyPaymentAccounts", x => x.Id);
                table.ForeignKey(
                    name: "FK_CompanyPaymentAccounts_Companies_CompanyId",
                    column: x => x.CompanyId,
                    principalTable: "Companies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "PaymentOrders",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                PublicId = table.Column<Guid>(type: "uuid", nullable: false),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                CreatedByUserId = table.Column<int>(type: "integer", nullable: false),
                IdempotencyKey = table.Column<Guid>(type: "uuid", nullable: false),
                Amount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CustomerId = table.Column<int>(type: "integer", nullable: true),
                CustomerName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                Notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                SaleSnapshotJson = table.Column<string>(type: "jsonb", nullable: false),
                SaleId = table.Column<int>(type: "integer", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                PaidAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                CancelledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                Version = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PaymentOrders", x => x.Id);
                table.CheckConstraint("CK_PaymentOrders_Amount_Positive", "\"Amount\" > 0");
                table.CheckConstraint("CK_PaymentOrders_Version_NonNegative", "\"Version\" >= 0");
                table.ForeignKey(
                    name: "FK_PaymentOrders_Companies_CompanyId",
                    column: x => x.CompanyId,
                    principalTable: "Companies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_PaymentOrders_Users_CreatedByUserId",
                    column: x => x.CreatedByUserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_PaymentOrders_Customers_CustomerId",
                    column: x => x.CustomerId,
                    principalTable: "Customers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_PaymentOrders_Sales_SaleId",
                    column: x => x.SaleId,
                    principalTable: "Sales",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "PaymentOrderItems",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                PaymentOrderId = table.Column<int>(type: "integer", nullable: false),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                ArticleId = table.Column<int>(type: "integer", nullable: false),
                Quantity = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                UnitPrice = table.Column<decimal>(type: "numeric(18,6)", nullable: false),
                LineTotal = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                TrackingModeSnapshot = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                ArticleNameSnapshot = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: true),
                ArticleCodeSnapshot = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PaymentOrderItems", x => x.Id);
                table.CheckConstraint("CK_PaymentOrderItems_Quantity_Positive", "\"Quantity\" > 0");
                table.CheckConstraint("CK_PaymentOrderItems_UnitPrice_NonNegative", "\"UnitPrice\" >= 0");
                table.CheckConstraint("CK_PaymentOrderItems_LineTotal_NonNegative", "\"LineTotal\" >= 0");
                table.ForeignKey(
                    name: "FK_PaymentOrderItems_PaymentOrders_PaymentOrderId",
                    column: x => x.PaymentOrderId,
                    principalTable: "PaymentOrders",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_PaymentOrderItems_Companies_CompanyId",
                    column: x => x.CompanyId,
                    principalTable: "Companies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_PaymentOrderItems_Articles_ArticleId",
                    column: x => x.ArticleId,
                    principalTable: "Articles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "PaymentAttempts",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                PaymentOrderId = table.Column<int>(type: "integer", nullable: false),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                CompanyPaymentAccountId = table.Column<int>(type: "integer", nullable: false),
                ProviderCode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                IdempotencyKey = table.Column<Guid>(type: "uuid", nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ExternalReference = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                ExternalTransactionId = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                ProviderStatus = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Amount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                ProviderResponseJson = table.Column<string>(type: "jsonb", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PaymentAttempts", x => x.Id);
                table.CheckConstraint("CK_PaymentAttempts_Amount_Positive", "\"Amount\" > 0");
                table.CheckConstraint("CK_PaymentAttempts_AttemptNumber_Positive", "\"AttemptNumber\" > 0");
                table.ForeignKey(
                    name: "FK_PaymentAttempts_PaymentOrders_PaymentOrderId",
                    column: x => x.PaymentOrderId,
                    principalTable: "PaymentOrders",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_PaymentAttempts_CompanyPaymentAccounts_CompanyPaymentAccountId",
                    column: x => x.CompanyPaymentAccountId,
                    principalTable: "CompanyPaymentAccounts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_PaymentAttempts_Companies_CompanyId",
                    column: x => x.CompanyId,
                    principalTable: "Companies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "InventoryReservations",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                PaymentOrderId = table.Column<int>(type: "integer", nullable: false),
                CompanyId = table.Column<int>(type: "integer", nullable: false),
                ArticleId = table.Column<int>(type: "integer", nullable: false),
                ArticleDetailId = table.Column<int>(type: "integer", nullable: true),
                Quantity = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ReleasedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ConsumedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InventoryReservations", x => x.Id);
                table.CheckConstraint("CK_InventoryReservations_Quantity_Positive", "\"Quantity\" > 0");
                table.CheckConstraint("CK_InventoryReservations_Status_Valid", "\"Status\" IN ('Active', 'Consumed', 'Released')");
                table.ForeignKey(
                    name: "FK_InventoryReservations_PaymentOrders_PaymentOrderId",
                    column: x => x.PaymentOrderId,
                    principalTable: "PaymentOrders",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_InventoryReservations_Companies_CompanyId",
                    column: x => x.CompanyId,
                    principalTable: "Companies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_InventoryReservations_Articles_ArticleId",
                    column: x => x.ArticleId,
                    principalTable: "Articles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_InventoryReservations_ArticleDetails_ArticleDetailId",
                    column: x => x.ArticleDetailId,
                    principalTable: "ArticleDetails",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_CompanyPaymentAccounts_Company_Provider_Environment",
            table: "CompanyPaymentAccounts",
            columns: new[] { "CompanyId", "ProviderCode", "Environment" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CompanyPaymentAccounts_MerchantCode",
            table: "CompanyPaymentAccounts",
            column: "MerchantCode");

        migrationBuilder.CreateIndex(
            name: "IX_PaymentOrders_PublicId",
            table: "PaymentOrders",
            column: "PublicId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PaymentOrders_Company_IdempotencyKey",
            table: "PaymentOrders",
            columns: new[] { "CompanyId", "IdempotencyKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PaymentOrders_CompanyId_Status_CreatedAtUtc",
            table: "PaymentOrders",
            columns: new[] { "CompanyId", "Status", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_PaymentOrders_Status_ExpiresAtUtc",
            table: "PaymentOrders",
            columns: new[] { "Status", "ExpiresAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_PaymentOrders_SaleId",
            table: "PaymentOrders",
            column: "SaleId",
            unique: true,
            filter: "\"SaleId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_PaymentOrderItems_PaymentOrderId_ArticleId",
            table: "PaymentOrderItems",
            columns: new[] { "PaymentOrderId", "ArticleId" });

        migrationBuilder.CreateIndex(
            name: "IX_PaymentOrderItems_CompanyId_ArticleId",
            table: "PaymentOrderItems",
            columns: new[] { "CompanyId", "ArticleId" });

        migrationBuilder.CreateIndex(
            name: "IX_PaymentAttempts_Company_IdempotencyKey",
            table: "PaymentAttempts",
            columns: new[] { "CompanyId", "IdempotencyKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PaymentAttempts_PaymentOrderId_AttemptNumber",
            table: "PaymentAttempts",
            columns: new[] { "PaymentOrderId", "AttemptNumber" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PaymentAttempts_ProviderCode_ExternalReference",
            table: "PaymentAttempts",
            columns: new[] { "ProviderCode", "ExternalReference" },
            unique: true,
            filter: "\"ExternalReference\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_PaymentAttempts_ProviderCode_ExternalTransactionId",
            table: "PaymentAttempts",
            columns: new[] { "ProviderCode", "ExternalTransactionId" },
            unique: true,
            filter: "\"ExternalTransactionId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_InventoryReservations_Company_Article_Status_Expires",
            table: "InventoryReservations",
            columns: new[] { "CompanyId", "ArticleId", "Status", "ExpiresAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_InventoryReservations_PaymentOrderId_Status",
            table: "InventoryReservations",
            columns: new[] { "PaymentOrderId", "Status" });

        migrationBuilder.CreateIndex(
            name: "IX_InventoryReservations_Active_ArticleDetail",
            table: "InventoryReservations",
            column: "ArticleDetailId",
            unique: true,
            filter: "\"Status\" = 'Active' AND \"ArticleDetailId\" IS NOT NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "PaymentAttempts");
        migrationBuilder.DropTable(name: "InventoryReservations");
        migrationBuilder.DropTable(name: "PaymentOrderItems");
        migrationBuilder.DropTable(name: "PaymentOrders");
        migrationBuilder.DropTable(name: "CompanyPaymentAccounts");
    }
}
