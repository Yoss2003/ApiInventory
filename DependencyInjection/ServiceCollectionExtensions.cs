using System.Text;
using InventoryAPI.Data;
using InventoryAPI.Repositories;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services;
using InventoryAPI.Security;
using InventoryAPI.Services.ImportExport;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
namespace InventoryAPI.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddInventoryDataAccess(
        this IServiceCollection services,
        string connectionString,
        IHostEnvironment environment)
    {
        services.AddDbContext<AppDbContext>(options =>
        {
            if (!environment.IsEnvironment("Testing"))
                options.UseNpgsql(connectionString);
        });

        services.AddScoped<IWorkFlow, WorkFlow>();
        services.AddScoped<IPessimisticLockRepository, PessimisticLockRepository>();

        return services;
    }

    public static IServiceCollection AddInventoryApplicationServices(
        this IServiceCollection services)
    {
        services.AddHostedService<ApprovalCleanupService>();
        services.AddHostedService<ImportBatchCleanupService>();
        services.AddHostedService<PaymentOrderExpirationService>();
        services.AddHostedService<SunatSubmissionWorker>();
        services.AddHttpClient();
        services.AddHttpClient("BrevoTransactionalEmail", client =>
            client.Timeout = TimeSpan.FromSeconds(20));
        services.AddHttpClient("DocumentDesignVision", client =>
            client.Timeout = TimeSpan.FromSeconds(90));
        services.AddSingleton<ExcelWorkbookBuilder>();

        services.AddScoped<IDecolectaTokenProvider, DecolectaTokenProvider>();
        services.AddScoped<IAccountReceivableService, AccountReceivableService>();
        services.AddScoped<IActionItemService, ActionItemService>();
        services.AddScoped<IArticleService, ArticleService>();
        services.AddScoped<IArticleExcelService, ArticleExcelService>();
        services.AddScoped<IArticleImportBatchService, ArticleImportBatchService>();
        services.AddScoped<IArticleImportCommitService, ArticleImportCommitService>();
        services.AddScoped<IBrandService, BrandService>();
        services.AddScoped<ICategoryService, CategoryService>();
        services.AddScoped<ICurrencyService, CurrencyService>();
        services.AddHttpClient<ICustomerService, CustomerService>(
            client => client.Timeout = TimeSpan.FromSeconds(20));
        services.AddScoped<ICustomerBenefitService, CustomerBenefitService>();
        services.AddScoped<ICustomerTypeDiscountService, CustomerTypeDiscountService>();
        services.AddScoped<IDateFormatService, DateFormatService>();
        services.AddScoped<IEmployeeService, EmployeeService>();
        services.AddScoped<IExportRouteService, ExportRouteService>();
        services.AddHttpClient<IExchangeRateService, ExchangeRateService>();
        services.AddHttpClient<ISupplierService, SupplierService>();
        services.AddScoped<IHistoryLogService, HistoryLogService>();
        services.AddScoped<IInstallmentPaymentService, InstallmentPaymentService>();
        services.AddScoped<IInventoryService, InventoryService>();
        services.AddScoped<ILanguageService, LanguageService>();
        services.AddScoped<IMeasurementUnitService, MeasurementUnitService>();
        services.AddScoped<IMovementService, MovementService>();
        services.AddScoped<INotificationService, NotificationService>();
        services.AddScoped<IParametersService, ParametersService>();
        services.AddScoped<IPermissionService, PermissionService>();
        services.AddScoped<IProfileService, ProfileService>();
        services.AddScoped<ICompanySettingsService, CompanySettingsService>();
        services.AddScoped<IRecoveryAttemptService, RecoveryAttemptService>();
        services.AddScoped<IRoleService, RoleService>();
        services.AddScoped<ISaleService, SaleService>();
        services.AddScoped<ISalesModeService, SalesModeService>();
        services.AddScoped<IThemeService, ThemeService>();
        services.AddScoped<ITimeZoneItemService, TimeZoneItemService>();
        services.AddScoped<IUserService, UserService>();
        services.AddScoped<IUserSessionService, UserSessionService>();
        services.AddScoped<ICompanyLicenseService, CompanyLicenseService>();
        services.AddScoped<InventoryAccessPolicy>();
        services.AddScoped<IRolePermissionService, RolePermissionService>();
        services.AddScoped<ICategoryMeasurementUnitService, CategoryMeasurementUnitService>();
        services.AddScoped<ISharedInventoryService, SharedInventoryService>();
        services.AddScoped<ICompanyService, CompanyService>();
        services.AddScoped<IEmployeePermissionService, EmployeePermissionService>();
        services.AddScoped<IFcmNotificationService, FcmNotificationService>();
        services.AddScoped<IInventoryScopeService, InventoryScopeService>();
        services.AddScoped<IInventoryReservationService, InventoryReservationService>();
        services.AddScoped<IWarehouseService, WarehouseService>();
        services.AddScoped<IWarehouseTransferService, WarehouseTransferService>();
        services.AddScoped<PaymentOrderExpirationProcessor>();
        services.AddScoped<ISunatBillingService, SunatBillingService>();
        services.AddScoped<IDocumentPrintTemplateService, DocumentPrintTemplateService>();
        services.AddScoped<ICompanyDocumentDesignService, CompanyDocumentDesignService>();
        services.AddScoped<IDocumentDesignRecognitionService, DocumentDesignRecognitionService>();
        services.AddScoped<SunatCpeProcessor>();
        services.AddSingleton<IPaymentCredentialProtector, PaymentCredentialProtector>();
        services.AddScoped<ICompanyPaymentAccountService, CompanyPaymentAccountService>();
        services.AddScoped<IPaymentAttemptService, PaymentAttemptService>();
        services.AddScoped<IPaymentAttemptDispatchService, PaymentAttemptDispatchService>();
        services.AddScoped<IPaymentOrderSettlementService, PaymentOrderSettlementService>();
        services.AddScoped<IPaymentProviderAdapterRegistry, PaymentProviderAdapterRegistry>();
        services.AddScoped<ISmtpTransport, SystemNetSmtpTransport>();
        services.AddScoped<IEmailSender, BrevoEmailSender>();
        services.AddScoped<IManagedUserRegistration, ManagedUserRegistration>();
        services.AddScoped<IUserCredentialMailer, UserCredentialMailer>();
        services.AddScoped<ILegacyMediaMigrator, LegacyMediaMigrator>();
        services.AddScoped<IUserManagementService, UserManagementService>();
        services.AddScoped<IDevCompanyService, DevCompanyService>();
        services.AddScoped<IPasswordRecoveryService, PasswordRecoveryService>();
        services.AddScoped<ICompanyLogoService, CompanyLogoService>();
        services.AddScoped<IArticleMediaService, ArticleMediaService>();
        services.AddScoped<IAssignmentService, AssignmentService>();
        services.AddScoped<ISerialUnitService, SerialUnitService>();
        services.AddHttpClient<IPrivateMediaStorage, PrivateMediaStorage>(
            client => client.Timeout = TimeSpan.FromSeconds(45));

        return services;
    }

    public static IServiceCollection AddInventoryAuthentication(
        this IServiceCollection services,
        IConfiguration configuration,
        string jwtKey)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = configuration["Jwt:Issuer"],
                    ValidAudience = configuration["Jwt:Audience"],
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey))
                };

                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = SessionSecurityValidator.ValidateAsync
                };
            });

        return services;
    }
}
