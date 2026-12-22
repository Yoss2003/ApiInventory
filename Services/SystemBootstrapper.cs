using System.ComponentModel.DataAnnotations;
using System.Data;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Security;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

/// <summary>
/// Seeds the fixed system roles, default personnel roles and, only when explicitly enabled, the first developer account.
/// Credentials are supplied through deployment secrets and are never logged or returned.
/// </summary>
public static class SystemBootstrapper
{
    private const int DeveloperRoleId = 1;
    private const int AdministratorRoleId = 2;
    private const int WorkerRoleId = 3;
    private const int GuestRoleId = 4;
    private const string CentralCompanyRuc = "00000000000";

    public static async Task EnsureAsync(
        AppDbContext db,
        IConfiguration configuration,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        var isPostgres = string.Equals(
            db.Database.ProviderName,
            "Npgsql.EntityFrameworkCore.PostgreSQL",
            StringComparison.Ordinal);

        await using var transaction = isPostgres
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;

        if (isPostgres)
        {
            // Serializa el bootstrap si Render inicia más de una instancia simultáneamente.
            await db.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(731904221);",
                cancellationToken);
        }

        await EnsureRolesAsync(db, cancellationToken);
        await SynchronizeRoleSequenceAsync(db, cancellationToken);

        if (await db.Users.AnyAsync(user => user.RoleId == DeveloperRoleId, cancellationToken))
        {
            logger.LogInformation("La cuenta desarrollador ya está inicializada.");
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
            return;
        }

        if (!bool.TryParse(configuration["Bootstrap:Developer:Enabled"], out var enabled) || !enabled)
        {
            throw new InvalidOperationException(
                "No existe una cuenta desarrollador. Configura Bootstrap__Developer__Enabled=true y las credenciales iniciales para completar el bootstrap.");
        }

        var username = configuration["Bootstrap:Developer:Username"]?.Trim();
        var email = configuration["Bootstrap:Developer:Email"]?.Trim();
        var firstName = configuration["Bootstrap:Developer:FirstName"]?.Trim();
        var lastName = configuration["Bootstrap:Developer:LastName"]?.Trim();
        var password = configuration["Bootstrap:Developer:Password"];

        if (string.IsNullOrWhiteSpace(username) || username.Length is < 3 or > 50 ||
            username.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Bootstrap__Developer__Username debe tener entre 3 y 50 caracteres y no contener espacios.");

        if (string.IsNullOrWhiteSpace(email) || email.Length > 254 ||
            !new EmailAddressAttribute().IsValid(email))
            throw new InvalidOperationException("Bootstrap__Developer__Email debe ser un correo válido.");

        if (string.IsNullOrWhiteSpace(firstName) || firstName.Length > 100)
            throw new InvalidOperationException("Bootstrap__Developer__FirstName debe tener entre 1 y 100 caracteres.");

        if (string.IsNullOrWhiteSpace(lastName) || lastName.Length > 100)
            throw new InvalidOperationException("Bootstrap__Developer__LastName debe tener entre 1 y 100 caracteres.");

        if (string.IsNullOrWhiteSpace(password) || password.Length is < 16 or > 128)
            throw new InvalidOperationException("Bootstrap__Developer__Password debe tener entre 16 y 128 caracteres.");

        var centralCompany = await db.Companies
            .SingleOrDefaultAsync(company => company.Ruc == CentralCompanyRuc, cancellationToken);

        if (centralCompany is null || !centralCompany.IsActive)
            throw new InvalidOperationException(
                "No se encontró activa la empresa Administración Central (RUC 00000000000) para asociar la cuenta desarrollador.");

        var usernameExists = await db.Users.AnyAsync(
            user => user.Username != null && user.Username.ToLower() == username.ToLower(),
            cancellationToken);
        var emailExists = await db.Users.AnyAsync(
            user => user.Email != null && user.Email.ToLower() == email.ToLower(),
            cancellationToken);

        if (usernameExists || emailExists)
            throw new InvalidOperationException(
                "Las credenciales iniciales del desarrollador coinciden con una cuenta existente. Usa un usuario y correo únicos.");

        var developer = new User
        {
            Username = username,
            Email = email,
            Password = PasswordHashService.HashPassword(password),
            RoleId = DeveloperRoleId,
            CompanyId = centralCompany.Id,
            IsActive = true,
            StatusId = 1,
            MustChangePassword = false,
            CreatedAt = DateTime.UtcNow
        };

        db.Users.Add(developer);
        await db.SaveChangesAsync(cancellationToken);

        db.Employees.Add(new Employee
        {
            UserId = developer.Id,
            CompanyId = centralCompany.Id,
            FirstName = firstName,
            LastName = lastName,
            IsActive = true,
            StatusId = 1
        });
        await db.SaveChangesAsync(cancellationToken);

        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        logger.LogWarning(
            "Se creó la cuenta inicial de desarrollador con UserId {UserId}. Retira los secretos Bootstrap__Developer del entorno después de verificar el acceso.",
            developer.Id);
    }

    private static async Task EnsureRolesAsync(
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        var expectedRoles = new[]
        {
            new Role
            {
                Id = DeveloperRoleId,
                Name = "Desarrollador",
                Description = "Acceso global de administración y soporte de OmniStock."
            },
            new Role
            {
                Id = AdministratorRoleId,
                Name = "Administrador",
                Description = "Administración de usuarios, inventarios y configuración de su empresa."
            },
            new Role
            {
                Id = WorkerRoleId,
                Name = "Trabajador",
                Description = "Acceso operativo configurable para el personal de la empresa."
            },
            new Role
            {
                Id = GuestRoleId,
                Name = "Invitado",
                Description = "Acceso de consulta configurable para usuarios invitados."
            }
        };

        foreach (var expected in expectedRoles)
        {
            var existing = await db.Roles.SingleOrDefaultAsync(
                role => role.Id == expected.Id,
                cancellationToken);

            if (existing is null)
            {
                db.Roles.Add(expected);
                continue;
            }

            if (!string.Equals(existing.Name, expected.Name, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"El rol reservado {expected.Id} debe llamarse '{expected.Name}', pero la base de datos contiene '{existing.Name}'.");
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task SynchronizeRoleSequenceAsync(
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(
                db.Database.ProviderName,
                "Npgsql.EntityFrameworkCore.PostgreSQL",
                StringComparison.Ordinal))
            return;

        await db.Database.ExecuteSqlRawAsync("""
            DO $roles_seed$
            DECLARE identity_sequence regclass;
            BEGIN
                identity_sequence := pg_get_serial_sequence('"Roles"', 'Id')::regclass;
                IF identity_sequence IS NULL THEN
                    RAISE EXCEPTION 'No se encontró la secuencia de Roles.Id';
                END IF;
                PERFORM setval(identity_sequence,
                    GREATEST(
                        COALESCE((SELECT MAX("Id") FROM "Roles"), 0),
                        nextval(identity_sequence)
                    ), true);
            END;
            $roles_seed$;
            """, cancellationToken);
    }
}
