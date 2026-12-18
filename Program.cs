using System.Threading.RateLimiting;
using FirebaseAdmin;
using Google.Apis.Auth.OAuth2;
using InventoryAPI.Data;
using InventoryAPI.DependencyInjection;
using InventoryAPI.Models;
using InventoryAPI.Services;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
var jwtKey = builder.Configuration["Jwt:Key"];
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("ConnectionStrings:DefaultConnection no está configurada.");
if (string.IsNullOrWhiteSpace(jwtKey) || (!builder.Environment.IsDevelopment() && jwtKey.Length < 32))
    throw new InvalidOperationException("Jwt:Key no está configurada o no cumple la longitud mínima de 32 caracteres.");

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = Microsoft.OpenApi.SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = Microsoft.OpenApi.ParameterLocation.Header,
        Description = "Introduce únicamente el token JWT de acceso. Swagger añadirá el prefijo Bearer."
    });
    options.AddSecurityRequirement(document => new Microsoft.OpenApi.OpenApiSecurityRequirement
    {
        [new Microsoft.OpenApi.OpenApiSecuritySchemeReference("Bearer", document)] = []
    });
});
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("auth", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    options.AddPolicy("external", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

builder.Services.AddInventoryDataAccess(connectionString, builder.Environment);
builder.Services.AddInventoryApplicationServices();
builder.Services.AddInventoryAuthentication(builder.Configuration, jwtKey);

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
allowedOrigins = allowedOrigins
    .Where(origin => !string.IsNullOrWhiteSpace(origin))
    .Select(origin =>
    {
        var normalizedOrigin = origin.Trim();
        if (!normalizedOrigin.Contains("://", StringComparison.Ordinal))
            normalizedOrigin = $"https://{normalizedOrigin}";

        if (!Uri.TryCreate(normalizedOrigin, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            (uri.AbsolutePath != "/" && uri.AbsolutePath.Length > 0) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException(
                $"Cors:AllowedOrigins contiene un origen inválido: '{origin}'.");
        }

        return uri.GetLeftPart(UriPartial.Authority);
    })
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

if (allowedOrigins.Length == 0 && builder.Environment.IsDevelopment())
    allowedOrigins = ["http://localhost:4200"];

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAngularApp", policy =>
    {
        if (allowedOrigins.Length > 0)
        {
            policy.WithOrigins(allowedOrigins)
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
        }
    });
});

if (!builder.Environment.IsDevelopment() && allowedOrigins.Length == 0)
    throw new InvalidOperationException("Cors:AllowedOrigins debe tener al menos un origen configurado en producción.");

// Render terminates TLS at its ingress and forwards the original scheme.
// Trust forwarded headers from the hosting proxy so HTTPS redirection and
// generated absolute URLs use the public request scheme.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

var app = builder.Build();
app.UseForwardedHeaders();

try
{
    var firebaseKeyPath = Path.Combine(app.Environment.ContentRootPath, "firebase-key.json");
    if (File.Exists(firebaseKeyPath))
    {
        string jsonCreds = File.ReadAllText(firebaseKeyPath);
#pragma warning disable CS0618
        FirebaseApp.Create(new AppOptions
        {
            Credential = GoogleCredential.FromJson(jsonCreds)
        });
#pragma warning restore CS0618
    }
    else
    {
        app.Logger.LogWarning("Archivo de credenciales Firebase no encontrado en {Path}.", firebaseKeyPath);
    }
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Error crítico al inicializar Firebase.");
}

var swaggerEnabled = app.Environment.IsDevelopment() ||
    app.Configuration.GetValue<bool>("Swagger:Enabled");
var swaggerUsername = app.Configuration["Swagger:Username"];
var swaggerPassword = app.Configuration["Swagger:Password"];

if (swaggerEnabled && !app.Environment.IsDevelopment() &&
    (string.IsNullOrWhiteSpace(swaggerUsername) || string.IsNullOrWhiteSpace(swaggerPassword)))
{
    throw new InvalidOperationException(
        "Swagger está habilitado en producción, pero faltan Swagger:Username y Swagger:Password.");
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler();
    app.UseHsts();
    app.UseHttpsRedirection();
}

// Swagger is opt-in in production and protected with HTTP Basic authentication.
// The credentials must be supplied through Render environment variables.
if (swaggerEnabled && !app.Environment.IsDevelopment())
{
    app.Use(async (context, next) =>
    {
        if (!context.Request.Path.StartsWithSegments("/swagger"))
        {
            await next();
            return;
        }

        var authorization = context.Request.Headers["Authorization"].ToString();
        var isValid = false;

        if (System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(
                authorization, out var header) &&
            string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(header.Parameter))
        {
            try
            {
                var credentials = System.Text.Encoding.UTF8.GetString(
                    Convert.FromBase64String(header.Parameter));
                var separator = credentials.IndexOf(':');
                if (separator >= 0)
                {
                    var suppliedUsername = credentials[..separator];
                    var suppliedPassword = credentials[(separator + 1)..];
                    var usernameMatches = System.Security.Cryptography.CryptographicOperations
                        .FixedTimeEquals(
                            System.Text.Encoding.UTF8.GetBytes(suppliedUsername),
                            System.Text.Encoding.UTF8.GetBytes(swaggerUsername!));
                    var passwordMatches = System.Security.Cryptography.CryptographicOperations
                        .FixedTimeEquals(
                            System.Text.Encoding.UTF8.GetBytes(suppliedPassword),
                            System.Text.Encoding.UTF8.GetBytes(swaggerPassword!));
                    isValid = usernameMatches & passwordMatches;
                }
            }
            catch (FormatException)
            {
                // Invalid Base64 credentials are treated as unauthorized.
            }
        }

        if (!isValid)
        {
            context.Response.Headers["WWW-Authenticate"] = "Basic realm=OmniStockSwagger";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        await next();
    });
}

if (swaggerEnabled)
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseStaticFiles();
app.UseRouting();
app.UseCors("AllowAngularApp");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

if (!app.Environment.IsEnvironment("Testing"))
{

    using (var scope = app.Services.CreateScope())
    {
        var services = scope.ServiceProvider;
        try
        {
            var context = services.GetRequiredService<AppDbContext>();
            await context.Database.MigrateAsync();

            if (!await context.Companies.AnyAsync())
            {
                var defaultCompany = new Company
                {
                    BusinessName = "Administración Central",
                    Ruc = "00000000000",
                    LogoUrl = null,
                    PrimaryColorHex = "#8A2BE2",
                    IsActive = true,
                    RegistrationDate = DateTime.UtcNow
                };

                context.Companies.Add(defaultCompany);
                await context.SaveChangesAsync();

                const int superAdminRoleId = 1;
                var superAdmins = await context.Users
                    .Where(u => u.CompanyId == null && u.RoleId == superAdminRoleId)
                    .ToListAsync();

                foreach (var admin in superAdmins)
                {
                    admin.CompanyId = defaultCompany.Id;
                }
                await context.SaveChangesAsync();
            }

            var bootstrapLogger = services.GetRequiredService<ILoggerFactory>()
                .CreateLogger("SystemBootstrapper");
            await SystemBootstrapper.EnsureAsync(context, builder.Configuration, bootstrapLogger);
            await ReferenceDataBootstrapper.EnsureAsync(context, bootstrapLogger);

            await InventoryProvisioner.EnsureExistingAsync(context);

            await using (var permissionsTx = await context.Database.BeginTransactionAsync())
            {
                await context.Database.ExecuteSqlRawAsync(
                    @"LOCK TABLE ""Permissions"" IN SHARE ROW EXCLUSIVE MODE;");
                await context.Database.ExecuteSqlRawAsync("""
                DO $permissions_seed$
                DECLARE identity_sequence regclass;
                BEGIN
                    identity_sequence := pg_get_serial_sequence('"Permissions"', 'Id')::regclass;
                    IF identity_sequence IS NULL THEN
                        RAISE EXCEPTION 'No se encontró la secuencia de Permissions.Id';
                    END IF;
                    PERFORM setval(identity_sequence,
                        GREATEST(
                            COALESCE((SELECT MAX("Id") FROM "Permissions"), 0),
                            nextval(identity_sequence)
                        ), true);
                END;
                $permissions_seed$;
                """);

                var registeredCodes = await context.Permissions
                    .Select(x => x.SystemCode)
                    .ToHashSetAsync(StringComparer.OrdinalIgnoreCase);
                var initialViewUsersSeed = !registeredCodes.Contains(InventoryPermissionCodes.ViewUsers);
                foreach (var (code, label) in InventoryPermissionCodes.Definitions)
                {
                    if (registeredCodes.Add(code))
                        context.Permissions.Add(new Permission { SystemCode = code, Name = label });
                }
                await context.SaveChangesAsync();

                if (initialViewUsersSeed && await context.Roles.AnyAsync(r => r.Id == 2))
                {
                    var codes = new[] { InventoryPermissionCodes.ViewUsers, InventoryPermissionCodes.ManageUsers };
                    var ids = await context.Permissions.Where(p => codes.Contains(p.SystemCode))
                        .Select(p => p.Id).ToListAsync();
                    var existingIds = await context.RolePermissions.Where(p => p.RoleId == 2)
                        .Select(p => p.PermissionId).ToHashSetAsync();
                    foreach (var id in ids)
                        if (!existingIds.Contains(id))
                            context.RolePermissions.Add(new RolePermission { RoleId = 2, PermissionId = id });
                    await context.SaveChangesAsync();
                }
                await permissionsTx.CommitAsync();
            }
        }
        catch (Exception ex)
        {
            var logger = services.GetRequiredService<ILogger<Program>>();
            logger.LogError(ex, "Ocurrió un error al aplicar las migraciones o preparar los inventarios.");
            throw;
        }
    }
}

if (args.Contains("--migrate-private-media", StringComparer.OrdinalIgnoreCase))
{
    using var migrationScope = app.Services.CreateScope();
    var migrator = migrationScope.ServiceProvider.GetRequiredService<ILegacyMediaMigrator>();
    await migrator.RunAsync();
    return;
}

app.Run();
public partial class Program { }