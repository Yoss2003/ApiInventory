using Microsoft.EntityFrameworkCore;
using InventoryAPI.Models;
using InventoryAPI.Models.Payments;

namespace InventoryAPI.Data
{
    public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
    {
        public DbSet<Inventory> Inventories { get; set; }
        public DbSet<Parameters> Parameters { get; set; }
        public DbSet<Category> Categories { get; set; }
        public DbSet<Brand> Brands { get; set; }
        public DbSet<Article> Articles { get; set; }
        public DbSet<Supplier> Suppliers { get; set; }
        public DbSet<ActionItem> Actions { get; set; }
        public DbSet<Language> Languages { get; set; }
        public DbSet<Theme> Themes { get; set; }
        public DbSet<Notification> Notifications { get; set; }
        public DbSet<TimeZoneItem> TimeZones { get; set; }
        public DbSet<Currency> Currencies { get; set; }
        public DbSet<DateFormat> DateFormats { get; set; }
        public DbSet<MeasurementUnit> MeasurementUnits { get; set; }
        public DbSet<SalesMode> SalesModes { get; set; }
        public DbSet<User> Users { get; set; }
        public DbSet<Role> Roles { get; set; }
        public DbSet<Permission> Permissions { get; set; }
        public DbSet<RolePermission> RolePermissions { get; set; }
        public DbSet<Employee> Employees { get; set; }
        public DbSet<Customer> Customers { get; set; }
        public DbSet<CustomerBenefit> CustomerBenefits { get; set; }
        public DbSet<SaleCustomerBenefitUsage> SaleCustomerBenefitUsages { get; set; }
        public DbSet<Profile> Profiles { get; set; }
        public DbSet<UserPreference> UserPreferences { get; set; }
        public DbSet<UserTwoFactorSetting> UserTwoFactorSettings { get; set; }
        public DbSet<CompanySettings> CompanySettings { get; set; }
        public DbSet<Company> Companies { get; set; }
        public DbSet<Movement> Movements { get; set; }
        public DbSet<AccountReceivable> AccountsReceivables { get; set; }
        public DbSet<InstallmentPayment> InstallmentPayments { get; set; }
        public DbSet<Sale> Sales { get; set; }
        public DbSet<SaleDetail> SaleDetails { get; set; }
        public DbSet<SaleInstallment> SaleInstallments { get; set; }
        public DbSet<SaleInstallmentReceipt> SaleInstallmentReceipts { get; set; }
        public DbSet<RecoveryAttempt> RecoveryAttempts { get; set; }
        public DbSet<HistoryLog> HistoryLogs { get; set; }
        public DbSet<ExportRoute> ExportRoutes { get; set; }
        public DbSet<ExchangeRate> ExchangeRates { get; set; }
        public DbSet<EmployeePermission> EmployeePermissions { get; set; }
        public DbSet<SharedInventory> SharedInventories { get; set; }
        public DbSet<CategoryMeasurementUnit> CategoryMeasurementUnits { get; set; }
        public DbSet<ArticleUnitOperation> ArticleUnitOperations { get; set; }
        public DbSet<CompanyLicense> CompanyLicenses { get; set; }
        public DbSet<PasswordRecoveryRequest> PasswordRecoveryRequests { get; set; }
        public DbSet<ArticleAssignment> ArticleAssignments { get; set; }
        public DbSet<ArticleAssignmentEvent> ArticleAssignmentEvents { get; set; }
        public DbSet<MovementCancellation> MovementCancellations { get; set; }
        public DbSet<SaleOperation> SaleOperations { get; set; }
        public DbSet<SaleCancellation> SaleCancellations { get; set; }
        public DbSet<CompanyLogo> CompanyLogos { get; set; }
        public DbSet<RefreshSession> RefreshSessions { get; set; }
        public DbSet<ImportBatch> ImportBatches { get; set; }
        public DbSet<CompanyPaymentAccount> CompanyPaymentAccounts { get; set; }
        public DbSet<PaymentOrder> PaymentOrders { get; set; }
        public DbSet<PaymentOrderItem> PaymentOrderItems { get; set; }
        public DbSet<PaymentAttempt> PaymentAttempts { get; set; }
        public DbSet<InventoryReservation> InventoryReservations { get; set; }
        public DbSet<CompanySunatSettings> CompanySunatSettings { get; set; }
        public DbSet<SunatElectronicDocument> SunatElectronicDocuments { get; set; }
        public DbSet<SunatDailySummary> SunatDailySummaries { get; set; }
        public DbSet<SunatDailySummaryDocument> SunatDailySummaryDocuments { get; set; }
        public DbSet<DocumentPrintTemplate> DocumentPrintTemplates { get; set; }
        public DbSet<CompanyDocumentDesign> CompanyDocumentDesigns { get; set; }
        public DbSet<Warehouse> Warehouses { get; set; }
        public DbSet<WarehouseStock> WarehouseStocks { get; set; }
        public DbSet<InventoryLot> InventoryLots { get; set; }
        public DbSet<SaleDetailLotAllocation> SaleDetailLotAllocations { get; set; }
        public DbSet<MovementLotAllocation> MovementLotAllocations { get; set; }
        public DbSet<WarehouseTransfer> WarehouseTransfers { get; set; }
        public DbSet<WarehouseTransferLine> WarehouseTransferLines { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            // Nunca puede haber dos inventarios maestros para una misma empresa.
            modelBuilder.Entity<Inventory>(e => {
                e.HasIndex(x => x.CompanyId)
                    .IsUnique()
                    .HasDatabaseName("IX_Inventories_CompanyId_Master")
                    .HasFilter("\"IsMaster\" = true");
            });
            modelBuilder.Entity<Category>(e => {
                e.HasIndex(x => new { x.CompanyId, x.NameKey }).IsUnique()
                    .HasDatabaseName("IX_Categories_MasterRoot_NameKey")
                    .HasFilter("\"ParentCategoryId\" IS NULL AND \"IsActive\" = true");
                e.HasIndex(x => new { x.CompanyId, x.ParentCategoryId, x.NameKey }).IsUnique()
                    .HasDatabaseName("IX_Categories_MasterChild_NameKey")
                    .HasFilter("\"ParentCategoryId\" IS NOT NULL AND \"IsActive\" = true");
            });
            modelBuilder.Entity<Supplier>(e => {
                e.HasIndex(x => new { x.CompanyId, x.Ruc }).IsUnique()
                    .HasDatabaseName("IX_Suppliers_Company_Ruc")
                    .HasFilter("\"IsActive\" = true");
            });
            modelBuilder.Entity<Brand>(e => {
                e.HasIndex(x => new { x.CompanyId, x.CategoryId, x.NameKey }).IsUnique()
                    .HasDatabaseName("IX_Brands_Company_Category_NameKey")
                    .HasFilter("\"IsActive\" = true");
            });
            modelBuilder.Entity<ArticleUnitOperation>(e => {
                e.HasIndex(x => x.ArticleDetailId).IsUnique().HasFilter("\"IsReversed\" = false");
                e.HasIndex(x => new { x.CompanyId, x.ArticleId, x.SaleId });
                e.HasIndex(x => new { x.CompanyId, x.ArticleId, x.AssignmentId });
                e.HasOne<ArticleDetails>().WithMany().HasForeignKey(x => x.ArticleDetailId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<CompanyLicense>(e => {
                e.HasIndex(x => x.CompanyId).IsUnique();
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<PasswordRecoveryRequest>(e => {
                e.HasIndex(x => x.TokenHash).IsUnique();
                e.HasIndex(x => new { x.UserId, x.RequestedAt });
                e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<UserTwoFactorSetting>(e =>
            {
                e.HasKey(x => new { x.UserId, x.CompanyId });
                e.Property(x => x.Secret).HasMaxLength(128).IsRequired();
                e.Property(x => x.UpdatedAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
                e.HasIndex(x => x.CompanyId);
                e.HasOne<User>().WithMany()
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
                e.HasOne<Company>().WithMany()
                    .HasForeignKey(x => x.CompanyId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<UserPreference>(e =>
            {
                e.Property(x => x.ShowThumbnails).HasDefaultValue(true);
                e.Property(x => x.CompactView).HasDefaultValue(false);
                e.Property(x => x.ReduceMotion).HasDefaultValue(false);
                e.HasIndex(x => new { x.CompanyId, x.UserId })
                    .IsUnique()
                    .HasDatabaseName("IX_UserPreferences_CompanyId_UserId");
                e.HasIndex(x => x.UserId);
                e.HasOne<User>().WithMany()
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
                e.HasOne<Company>().WithMany()
                    .HasForeignKey(x => x.CompanyId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<CompanySettings>(e =>
            {
                e.Property(x => x.CustomerTypeDiscountsJson).HasColumnType("text");
                e.Property(x => x.ApplyLateFee).HasDefaultValue(false);
                e.HasIndex(x => x.CompanyId)
                    .IsUnique()
                    .HasDatabaseName("IX_CompanySettings_CompanyId");
                e.HasOne<Company>().WithOne()
                    .HasForeignKey<CompanySettings>(x => x.CompanyId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<AccountReceivable>()
                .Property(a => a.InstallmentAmount).HasColumnType("decimal(18,2)");

            modelBuilder.Entity<ArticleAssignment>(e =>
            {
                e.HasIndex(x => x.OperationKey).IsUnique();
                e.HasIndex(x => new { x.CompanyId, x.InventoryId, x.ArticleId });
                e.HasIndex(x => new { x.CompanyId, x.RecipientUserId });
                e.HasOne<Inventory>().WithMany().HasForeignKey(x => x.InventoryId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Article>().WithMany().HasForeignKey(x => x.ArticleId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<User>().WithMany().HasForeignKey(x => x.RecipientUserId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<CustomerBenefit>(e =>
            {
                e.Property(x => x.Value).HasPrecision(18, 2);
                e.HasIndex(x => x.CustomerId);
                e.HasIndex(x => new { x.CompanyId, x.CustomerId, x.IsActive });
                e.HasOne(x => x.Customer).WithMany(x => x.Benefits)
                    .HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId)
                    .OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<Sale>(e =>
            {
                e.HasIndex(x => x.CustomerId);
                e.HasIndex(x => new { x.CompanyId, x.CustomerId });
                e.HasOne(x => x.Customer).WithMany(x => x.Sales)
                    .HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<SaleCustomerBenefitUsage>(e =>
            {
                e.Property(x => x.BenefitValueSnapshot).HasPrecision(18, 2);
                e.Property(x => x.DiscountAmount).HasPrecision(18, 2);
                e.Property(x => x.BenefitNameSnapshot).HasMaxLength(150).IsRequired();
                e.Property(x => x.BenefitTypeSnapshot).HasMaxLength(40).IsRequired();
                e.HasIndex(x => x.CustomerBenefitId);
                e.HasIndex(x => x.CustomerId);
                e.HasIndex(x => x.SaleId).IsUnique();
                e.HasIndex(x => new { x.CompanyId, x.CustomerId });
                e.HasOne(x => x.Sale).WithMany(x => x.BenefitUsages)
                    .HasForeignKey(x => x.SaleId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne(x => x.Customer).WithMany()
                    .HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne(x => x.CustomerBenefit).WithMany(x => x.Usages)
                    .HasForeignKey(x => x.CustomerBenefitId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<SaleInstallment>(e =>
            {
                e.Property(x => x.InstallmentAmount).HasPrecision(18, 2);
                e.Property(x => x.PaidAmount).HasPrecision(18, 2);
                e.Property(x => x.DueDate).HasColumnType("date");
                e.HasIndex(x => new { x.SaleId, x.InstallmentNumber }).IsUnique();
                e.HasIndex(x => new { x.CompanyId, x.DueDate });
                e.HasOne(x => x.Sale).WithMany(x => x.Installments)
                    .HasForeignKey(x => x.SaleId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<SaleInstallmentReceipt>(e =>
            {
                e.Property(x => x.Amount).HasPrecision(18, 2);
                e.HasIndex(x => x.OperationKey).IsUnique();
                e.HasIndex(x => new { x.CompanyId, x.SaleInstallmentId });
                e.HasOne(x => x.SaleInstallment).WithMany(x => x.Receipts)
                    .HasForeignKey(x => x.SaleInstallmentId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<SaleOperation>().HasIndex(x => x.OperationKey).IsUnique();
            modelBuilder.Entity<SaleCancellation>().HasIndex(x => x.SaleId).IsUnique();
            modelBuilder.Entity<MovementLotAllocation>(e =>
            {
                e.Property(x => x.LotCodeSnapshot).HasMaxLength(80).IsRequired();
                e.Property(x => x.Effect).HasMaxLength(24).IsRequired();
                e.Property(x => x.Quantity).HasPrecision(18, 2);
                e.HasIndex(x => new { x.MovementId, x.InventoryLotId, x.Effect }).IsUnique();
                e.HasIndex(x => new { x.CompanyId, x.MovementId });
                e.HasOne<Movement>().WithMany().HasForeignKey(x => x.MovementId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<InventoryLot>().WithMany().HasForeignKey(x => x.InventoryLotId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Warehouse>().WithMany().HasForeignKey(x => x.WarehouseId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
                e.ToTable("MovementLotAllocations", t =>
                {
                    t.HasCheckConstraint("CK_MovementLotAllocations_Quantity_Positive", "\"Quantity\" > 0");
                    t.HasCheckConstraint("CK_MovementLotAllocations_Effect_Valid", "\"Effect\" IN ('Receipt', 'Issue', 'Restore', 'ReceiptReversal')");
                });
            });
            modelBuilder.Entity<MovementCancellation>(e =>
            {
                e.HasIndex(x => x.OriginalMovementId).IsUnique();
                e.HasIndex(x => x.ReversalMovementId).IsUnique();
            });
            modelBuilder.Entity<ArticleDetails>(e =>
            {
                e.HasIndex(x => x.WarehouseId);
                e.HasOne<Warehouse>().WithMany()
                    .HasForeignKey(x => x.WarehouseId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<ArticleAssignmentEvent>(e =>
            {
                e.HasIndex(x => x.OperationKey).IsUnique();
                e.HasOne(x => x.Assignment).WithMany(x => x.Events)
                    .HasForeignKey(x => x.AssignmentId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<CompanyLogo>(e => {
                e.HasKey(x => x.CompanyId);
                e.Property(x => x.ContentType).HasMaxLength(32).IsRequired();
                e.Property(x => x.Content).IsRequired();
                e.HasOne<Company>().WithOne()
                    .HasForeignKey<CompanyLogo>(x => x.CompanyId)
                    .OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<RefreshSession>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
                e.HasIndex(x => x.TokenHash).IsUnique();
                e.HasIndex(x => new { x.UserId, x.CompanyId, x.ExpiresAt });
                e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<ImportBatch>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Module).HasMaxLength(32).IsRequired();
                e.Property(x => x.SchemaVersion).HasMaxLength(20).IsRequired();
                e.Property(x => x.OriginalFileName).HasMaxLength(255).IsRequired();
                e.Property(x => x.FileHashSha256).HasMaxLength(64).IsRequired();
                e.Property(x => x.Status).HasMaxLength(32).IsRequired();
                e.Property(x => x.NormalizedDataJson).HasColumnType("jsonb").IsRequired();
                e.Property(x => x.PreviewJson).HasColumnType("jsonb").IsRequired();
                e.Property(x => x.CommitResultJson).HasColumnType("jsonb");
                e.HasIndex(x => x.ExpiresAtUtc);
                e.HasIndex(x => new { x.CompanyId, x.InventoryId, x.UserId, x.CreatedAtUtc });
                e.HasIndex(x => new { x.CompanyId, x.InventoryId, x.UserId, x.FileHashSha256 });
            });

            modelBuilder.Entity<CompanyPaymentAccount>(e =>
            {
                e.Property(x => x.ProviderCode).HasMaxLength(32).IsRequired();
                e.Property(x => x.Environment).HasMaxLength(16).IsRequired();
                e.Property(x => x.MerchantCode).HasMaxLength(100).IsRequired();
                e.Property(x => x.ProtectedCredentials).HasColumnType("text").IsRequired();
                e.Property(x => x.Status).HasMaxLength(24).IsRequired();
                e.HasIndex(x => new { x.CompanyId, x.ProviderCode, x.Environment })
                    .IsUnique()
                    .HasDatabaseName("IX_CompanyPaymentAccounts_Company_Provider_Environment");
                e.HasIndex(x => x.MerchantCode)
                    .HasDatabaseName("IX_CompanyPaymentAccounts_MerchantCode");
                e.HasOne<Company>().WithMany()
                    .HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<PaymentOrder>(e =>
            {
                e.Property(x => x.Amount).HasPrecision(18, 2);
                e.Property(x => x.Version).HasDefaultValue(0).IsConcurrencyToken();
                e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
                e.Property(x => x.Status).HasMaxLength(32).IsRequired();
                e.Property(x => x.CustomerName).HasMaxLength(255);
                e.Property(x => x.Notes).HasMaxLength(500);
                e.Property(x => x.SaleSnapshotJson).HasColumnType("jsonb").IsRequired();
                e.HasIndex(x => x.PublicId).IsUnique();
                e.HasIndex(x => new { x.CompanyId, x.IdempotencyKey }).IsUnique()
                    .HasDatabaseName("IX_PaymentOrders_Company_IdempotencyKey");
                e.HasIndex(x => new { x.CompanyId, x.Status, x.CreatedAtUtc });
                e.HasIndex(x => new { x.Status, x.ExpiresAtUtc });
                e.HasIndex(x => x.SaleId).IsUnique()
                    .HasFilter("\"SaleId\" IS NOT NULL");
                e.HasOne<Company>().WithMany()
                    .HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<User>().WithMany()
                    .HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Customer>().WithMany()
                    .HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Sale>().WithMany()
                    .HasForeignKey(x => x.SaleId).OnDelete(DeleteBehavior.Restrict);
                e.ToTable(t =>
                {
                    t.HasCheckConstraint("CK_PaymentOrders_Amount_Positive", "\"Amount\" > 0");
                    t.HasCheckConstraint("CK_PaymentOrders_Version_NonNegative", "\"Version\" >= 0");
                });
            });

            modelBuilder.Entity<PaymentOrderItem>(e =>
            {
                e.Property(x => x.Quantity).HasPrecision(18, 2);
                e.Property(x => x.UnitPrice).HasPrecision(18, 6);
                e.Property(x => x.LineTotal).HasPrecision(18, 2);
                e.Property(x => x.TrackingModeSnapshot).HasMaxLength(24).IsRequired();
                e.Property(x => x.ArticleNameSnapshot).HasMaxLength(250);
                e.Property(x => x.ArticleCodeSnapshot).HasMaxLength(100);
                e.HasIndex(x => new { x.PaymentOrderId, x.ArticleId });
                e.HasIndex(x => new { x.CompanyId, x.ArticleId });
                e.HasOne<PaymentOrder>().WithMany()
                    .HasForeignKey(x => x.PaymentOrderId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Article>().WithMany()
                    .HasForeignKey(x => x.ArticleId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Company>().WithMany()
                    .HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
                e.ToTable(t =>
                {
                    t.HasCheckConstraint("CK_PaymentOrderItems_Quantity_Positive", "\"Quantity\" > 0");
                    t.HasCheckConstraint("CK_PaymentOrderItems_UnitPrice_NonNegative", "\"UnitPrice\" >= 0");
                    t.HasCheckConstraint("CK_PaymentOrderItems_LineTotal_NonNegative", "\"LineTotal\" >= 0");
                });
            });

            modelBuilder.Entity<PaymentAttempt>(e =>
            {
                e.Property(x => x.ProviderCode).HasMaxLength(32).IsRequired();
                e.Property(x => x.Status).HasMaxLength(32).IsRequired();
                e.Property(x => x.ExternalReference).HasMaxLength(120);
                e.Property(x => x.ExternalTransactionId).HasMaxLength(120);
                e.Property(x => x.ProviderStatus).HasMaxLength(64);
                e.Property(x => x.Amount).HasPrecision(18, 2);
                e.Property(x => x.Currency).HasMaxLength(3).IsRequired();
                e.Property(x => x.ProviderResponseJson).HasColumnType("jsonb");
                e.HasIndex(x => new { x.CompanyId, x.IdempotencyKey }).IsUnique()
                    .HasDatabaseName("IX_PaymentAttempts_Company_IdempotencyKey");
                e.HasIndex(x => new { x.PaymentOrderId, x.AttemptNumber }).IsUnique();
                e.HasIndex(x => new { x.ProviderCode, x.ExternalReference }).IsUnique()
                    .HasFilter("\"ExternalReference\" IS NOT NULL");
                e.HasIndex(x => new { x.ProviderCode, x.ExternalTransactionId }).IsUnique()
                    .HasFilter("\"ExternalTransactionId\" IS NOT NULL");
                e.HasOne<PaymentOrder>().WithMany()
                    .HasForeignKey(x => x.PaymentOrderId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<CompanyPaymentAccount>().WithMany()
                    .HasForeignKey(x => x.CompanyPaymentAccountId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Company>().WithMany()
                    .HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
                e.ToTable(t =>
                {
                    t.HasCheckConstraint("CK_PaymentAttempts_Amount_Positive", "\"Amount\" > 0");
                    t.HasCheckConstraint("CK_PaymentAttempts_AttemptNumber_Positive", "\"AttemptNumber\" > 0");
                });
            });

            modelBuilder.Entity<InventoryReservation>(e =>
            {
                e.Property(x => x.Quantity).HasPrecision(18, 2);
                e.Property(x => x.Status).HasMaxLength(16).IsRequired();
                e.HasIndex(x => new { x.CompanyId, x.ArticleId, x.Status, x.ExpiresAtUtc })
                    .HasDatabaseName("IX_InventoryReservations_Company_Article_Status_Expires");
                e.HasIndex(x => new { x.PaymentOrderId, x.Status });
                e.HasIndex(x => new { x.WarehouseId, x.Status });
                e.HasIndex(x => x.ArticleDetailId).IsUnique()
                    .HasFilter("\"Status\" = 'Active' AND \"ArticleDetailId\" IS NOT NULL")
                    .HasDatabaseName("IX_InventoryReservations_Active_ArticleDetail");
                e.HasOne<PaymentOrder>().WithMany()
                    .HasForeignKey(x => x.PaymentOrderId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Article>().WithMany()
                    .HasForeignKey(x => x.ArticleId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Warehouse>().WithMany()
                    .HasForeignKey(x => x.WarehouseId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<ArticleDetails>().WithMany()
                    .HasForeignKey(x => x.ArticleDetailId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Company>().WithMany()
                    .HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
                e.ToTable(t =>
                {
                    t.HasCheckConstraint("CK_InventoryReservations_Quantity_Positive", "\"Quantity\" > 0");
                    t.HasCheckConstraint("CK_InventoryReservations_Status_Valid", "\"Status\" IN ('Active', 'Consumed', 'Released')");
                });
            });

            modelBuilder.Entity<CompanySunatSettings>(e =>
            {
                e.HasIndex(x => x.CompanyId).IsUnique();
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<SunatElectronicDocument>(e =>
            {
                e.HasIndex(x => x.SaleId).IsUnique();
                e.HasIndex(x => new { x.CompanyId, x.DocumentType, x.Series, x.Number }).IsUnique()
                    .HasFilter("\"Number\" > 0");
                e.HasIndex(x => new { x.Status, x.NextAttemptAtUtc });
                e.HasOne<Sale>().WithMany().HasForeignKey(x => x.SaleId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<SunatDailySummary>(e =>
            {
                e.HasIndex(x => new { x.CompanyId, x.ReferenceDate, x.SequenceNumber }).IsUnique();
                e.HasIndex(x => new { x.Status, x.NextAttemptAtUtc });
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<DocumentPrintTemplate>(e =>
            {
                e.HasIndex(x => new { x.CompanyId, x.DocumentType }).IsUnique();
                e.Property(x => x.Version).IsConcurrencyToken();
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<CompanyDocumentDesign>(e =>
            {
                e.HasIndex(x => x.CompanyId);
                e.HasIndex(x => new { x.CompanyId, x.IsActiveForInvoice }).IsUnique()
                    .HasFilter("\"IsActiveForInvoice\" = true");
                e.HasIndex(x => new { x.CompanyId, x.IsActiveForReceipt }).IsUnique()
                    .HasFilter("\"IsActiveForReceipt\" = true");
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<Warehouse>(e => { e.HasIndex(x => new { x.InventoryId, x.Code }).IsUnique(); e.HasIndex(x => new { x.InventoryId, x.IsDefault }).IsUnique().HasFilter("\"IsDefault\" = true"); e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict); e.HasOne<Inventory>().WithMany().HasForeignKey(x => x.InventoryId).OnDelete(DeleteBehavior.Restrict); });
            modelBuilder.Entity<WarehouseStock>(e => { e.Property(x => x.Quantity).HasPrecision(18, 2); e.HasIndex(x => new { x.WarehouseId, x.ArticleId }).IsUnique(); e.HasOne<Warehouse>().WithMany().HasForeignKey(x => x.WarehouseId).OnDelete(DeleteBehavior.Restrict); e.HasOne<Article>().WithMany().HasForeignKey(x => x.ArticleId).OnDelete(DeleteBehavior.Restrict); e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict); });
            modelBuilder.Entity<InventoryLot>(e => { e.Property(x => x.ReceivedQuantity).HasPrecision(18, 2); e.Property(x => x.AvailableQuantity).HasPrecision(18, 2); e.HasIndex(x => new { x.WarehouseId, x.ArticleId, x.LotCode }).IsUnique(); e.HasIndex(x => new { x.CompanyId, x.ExpiresOn }); e.HasOne<Warehouse>().WithMany().HasForeignKey(x => x.WarehouseId).OnDelete(DeleteBehavior.Restrict); e.HasOne<Article>().WithMany().HasForeignKey(x => x.ArticleId).OnDelete(DeleteBehavior.Restrict); e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict); });
            modelBuilder.Entity<WarehouseTransfer>(e => { e.HasIndex(x => new { x.CompanyId, x.IdempotencyKey }).IsUnique(); e.HasIndex(x => new { x.CompanyId, x.CreatedAtUtc }); e.HasOne<Warehouse>().WithMany().HasForeignKey(x => x.SourceWarehouseId).OnDelete(DeleteBehavior.Restrict); e.HasOne<Warehouse>().WithMany().HasForeignKey(x => x.DestinationWarehouseId).OnDelete(DeleteBehavior.Restrict); e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict); e.HasOne<Inventory>().WithMany().HasForeignKey(x => x.InventoryId).OnDelete(DeleteBehavior.Restrict); e.HasOne<User>().WithMany().HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict); });
            modelBuilder.Entity<SaleDetailLotAllocation>(e =>
            {
                e.Property(x => x.LotCodeSnapshot).HasMaxLength(80).IsRequired();
                e.Property(x => x.Quantity).HasPrecision(18, 2);
                e.ToTable(t => t.HasCheckConstraint("CK_SaleDetailLotAllocations_Quantity_Positive", "\"Quantity\" > 0"));
                e.HasIndex(x => new { x.SaleDetailId, x.InventoryLotId }).IsUnique();
                e.HasIndex(x => new { x.CompanyId, x.SaleId });
                e.HasOne<Sale>().WithMany().HasForeignKey(x => x.SaleId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<SaleDetail>().WithMany().HasForeignKey(x => x.SaleDetailId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<InventoryLot>().WithMany().HasForeignKey(x => x.InventoryLotId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Warehouse>().WithMany().HasForeignKey(x => x.WarehouseId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<WarehouseTransferLine>(e => { e.Property(x => x.Quantity).HasPrecision(18, 2); e.HasIndex(x => new { x.TransferId, x.ArticleId, x.InventoryLotId }).IsUnique(); e.HasOne<WarehouseTransfer>().WithMany().HasForeignKey(x => x.TransferId).OnDelete(DeleteBehavior.Restrict); e.HasOne<Article>().WithMany().HasForeignKey(x => x.ArticleId).OnDelete(DeleteBehavior.Restrict); e.HasOne<InventoryLot>().WithMany().HasForeignKey(x => x.InventoryLotId).OnDelete(DeleteBehavior.Restrict); });
            modelBuilder.Entity<SunatDailySummaryDocument>(e =>
            {
                e.HasIndex(x => new { x.SummaryId, x.ElectronicDocumentId }).IsUnique();
                e.HasOne<SunatDailySummary>().WithMany().HasForeignKey(x => x.SummaryId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<SunatElectronicDocument>().WithMany().HasForeignKey(x => x.ElectronicDocumentId).OnDelete(DeleteBehavior.Restrict);
                e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            });

        }
    }
}
