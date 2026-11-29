using System.Threading.RateLimiting;
using FirebaseAdmin;
using Google.Apis.Auth.OAuth2;
using InventoryAPI.Data;
using InventoryAPI.DependencyInjection;
using InventoryAPI.Models;
using InventoryAPI.Security;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
var jwtKey = builder.Configuration["Jwt:Key"];
var encryptionKey = builder.Configuration["Security:EncryptionKey"];
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("ConnectionStrings:DefaultConnection no está configurada.");
if (string.IsNullOrWhiteSpace(jwtKey) || (!builder.Environment.IsDevelopment() && jwtKey.Length < 32))
    throw new InvalidOperationException("Jwt:Key no está configurada o no cumple la longitud mínima de 32 caracteres.");
if (string.IsNullOrWhiteSpace(encryptionKey))
{
    if (builder.Environment.IsDevelopment())
        encryptionKey = jwtKey;
    else
        throw new InvalidOperationException("Security:EncryptionKey no está configurada en producción.");
}
else if (!builder.Environment.IsDevelopment() && encryptionKey.Length < 32)
{
    throw new InvalidOperationException("Security:EncryptionKey debe tener al menos 32 caracteres en producción.");
}
if (!builder.Environment.IsDevelopment() && string.Equals(encryptionKey, jwtKey, StringComparison.Ordinal))
    throw new InvalidOperationException("Security:EncryptionKey debe ser distinta a Jwt:Key en producción.");

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("auth", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    options.AddPolicy("external", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

builder.Services.AddInventoryDataAccess(connectionString, builder.Environment);
builder.Services.AddInventoryApplicationServices(encryptionKey);
builder.Services.AddInventoryAuthentication(builder.Configuration, jwtKey);

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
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

var app = builder.Build();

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

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler();
    app.UseHsts();
    app.UseHttpsRedirection();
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
                    LogoUrl = "dotnet_bot.png",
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

if (args.Contains("--migrate-smtp-secrets", StringComparer.OrdinalIgnoreCase))
{
    using var migrateScope = app.Services.CreateScope();
    var db = migrateScope.ServiceProvider.GetRequiredService<AppDbContext>();
    var protector = migrateScope.ServiceProvider.GetRequiredService<ISecretProtector>();
    var logger = migrateScope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    var profiles = await db.Profiles
        .Where(p => p.SmtpPassword != null && p.SmtpPassword != "")
        .ToListAsync();

    int migrated = 0;
    foreach (var profile in profiles)
    {
        var updated = protector.ProtectStoredValue(profile.SmtpPassword);
        if (!string.Equals(updated, profile.SmtpPassword, StringComparison.Ordinal))
        {
            profile.SmtpPassword = updated;
            migrated++;
        }
    }

    if (migrated > 0)
        await db.SaveChangesAsync();

    logger.LogInformation("Migración SMTP completada. Perfiles cifrados: {Migrated}.", migrated);
    return;
}

app.Run();
public partial class Program { }