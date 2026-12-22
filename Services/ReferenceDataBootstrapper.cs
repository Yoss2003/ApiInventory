using System.Data;
using InventoryAPI.Data;
using InventoryAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

/// <summary>
/// Initializes the reference catalogs required by WebInventory.
/// Fixed IDs are intentional: inventory-units.ts uses the MeasurementUnits IDs as a contract.
/// </summary>
public static class ReferenceDataBootstrapper
{
    private const string DefaultDateFormat = "dd/MM/yyyy";
    private const string DefaultTimeZone = "America/Lima";

    private static readonly MeasurementUnit[] MeasurementUnits =
    [
        new() { Id = 1, UnitName = "Unidad", Abbreviation = "und" },
        new() { Id = 2, UnitName = "Contenedor", Abbreviation = "cont." },
        new() { Id = 3, UnitName = "Tarima", Abbreviation = "tar." },
        new() { Id = 4, UnitName = "Master Carton", Abbreviation = "MC" },
        new() { Id = 5, UnitName = "Paquete", Abbreviation = "paq." },
        new() { Id = 6, UnitName = "Docena", Abbreviation = "doc." },
        new() { Id = 7, UnitName = "Blíster", Abbreviation = "blíst." },
        new() { Id = 8, UnitName = "Juego", Abbreviation = "jgo." },
        new() { Id = 9, UnitName = "Kilogramo", Abbreviation = "kg" },
        new() { Id = 10, UnitName = "Tonelada", Abbreviation = "t" },
        new() { Id = 11, UnitName = "Litro", Abbreviation = "L" },
        new() { Id = 12, UnitName = "Galón", Abbreviation = "gal" },
        new() { Id = 13, UnitName = "Metro Lineal", Abbreviation = "m" },
        new() { Id = 14, UnitName = "Metro Cuadrado", Abbreviation = "m²" },
        new() { Id = 15, UnitName = "Metro Cúbico", Abbreviation = "m³" },
        new() { Id = 17, UnitName = "Cajas", Abbreviation = "caja" },
        new() { Id = 20, UnitName = "Gramos", Abbreviation = "g" },
        new() { Id = 21, UnitName = "Mililitros", Abbreviation = "mL" },
        new() { Id = 23, UnitName = "Metros", Abbreviation = "m" },
        new() { Id = 24, UnitName = "Centímetros", Abbreviation = "cm" },
        new() { Id = 26, UnitName = "Pallets", Abbreviation = "pal." },
        new() { Id = 27, UnitName = "Libras", Abbreviation = "lb" },
        new() { Id = 28, UnitName = "Onzas", Abbreviation = "oz" },
        new() { Id = 29, UnitName = "Pares", Abbreviation = "par" }
    ];

    private static readonly Currency[] Currencies =
    [
        new() { Id = 1, CurrencyCode = "PEN", CurrencyName = "Sol peruano" },
        new() { Id = 2, CurrencyCode = "USD", CurrencyName = "Dólar estadounidense" },
        new() { Id = 3, CurrencyCode = "EUR", CurrencyName = "Euro" }
    ];

    private static readonly Language[] Languages =
    [
        new() { Id = 1, LanguageName = "Español" }
    ];

    private static readonly Theme[] Themes =
    [
        new() { Id = 1, ThemeName = "Claro" },
        new() { Id = 2, ThemeName = "Oscuro" }
    ];

    private static readonly DateFormat[] DateFormats =
    [
        new() { Id = 1, FormatName = DefaultDateFormat },
        new() { Id = 2, FormatName = "dd-MM-yyyy" },
        new() { Id = 3, FormatName = "yyyy-MM-dd" }
    ];

    private static readonly TimeZoneItem[] TimeZones =
    [
        new() { Id = 1, TimeZoneName = DefaultTimeZone },
        new() { Id = 2, TimeZoneName = "UTC" }
    ];

    public static async Task EnsureAsync(
        AppDbContext db,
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
            // Prevent duplicate bootstrap inserts when multiple API instances start together.
            await db.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(731904222);",
                cancellationToken);
        }

        await EnsureFixedCatalogAsync(
            db.MeasurementUnits, MeasurementUnits,
            item => item.Id,
            (left, right) => left.UnitName == right.UnitName && left.Abbreviation == right.Abbreviation,
            "MeasurementUnits", cancellationToken);

        await EnsureFixedCatalogAsync(
            db.Currencies, Currencies,
            item => item.Id,
            (left, right) => left.CurrencyCode == right.CurrencyCode && left.CurrencyName == right.CurrencyName,
            "Currencies", cancellationToken);

        await EnsureFixedCatalogAsync(
            db.Languages, Languages,
            item => item.Id,
            (left, right) => left.LanguageName == right.LanguageName,
            "Languages", cancellationToken);

        await EnsureFixedCatalogAsync(
            db.Themes, Themes,
            item => item.Id,
            (left, right) => left.ThemeName == right.ThemeName,
            "Themes", cancellationToken);

        await EnsureFixedCatalogAsync(
            db.DateFormats, DateFormats,
            item => item.Id,
            (left, right) => left.FormatName == right.FormatName,
            "DateFormats", cancellationToken);

        await EnsureFixedCatalogAsync(
            db.TimeZones, TimeZones,
            item => item.Id,
            (left, right) => left.TimeZoneName == right.TimeZoneName,
            "TimeZones", cancellationToken);

        await db.SaveChangesAsync(cancellationToken);

        if (isPostgres)
        {
            foreach (var table in new[]
            {
                "MeasurementUnits", "Currencies", "Languages", "Themes", "DateFormats", "TimeZones"
            })
            {
                await SynchronizeIdentitySequenceAsync(db, table, cancellationToken);
            }
        }

        var companies = await db.Companies
            .AsNoTracking()
            .Select(company => company.Id)
            .ToListAsync(cancellationToken);

        foreach (var companyId in companies)
        {
            if (!await db.CompanySettings.AnyAsync(
                    settings => settings.CompanyId == companyId, cancellationToken))
            {
                db.CompanySettings.Add(new CompanySettings
                {
                    CompanyId = companyId,
                    DateFormatId = 1,
                    TimeZoneId = 1,
                    ApplyLateFee = false,
                    GraceDays = 0
                });
            }

            if (!await db.Notifications.AnyAsync(
                    notification => notification.CompanyId == companyId &&
                        notification.NotificationName == "Correo",
                    cancellationToken))
            {
                db.Notifications.Add(new Notification
                {
                    CompanyId = companyId,
                    NotificationName = "Correo"
                });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        logger.LogInformation(
            "Catálogos de referencia verificados: {UnitCount} unidades, {CurrencyCount} monedas, {LanguageCount} idiomas, {ThemeCount} temas, {DateFormatCount} formatos y {TimeZoneCount} zonas horarias.",
            MeasurementUnits.Length, Currencies.Length, Languages.Length,
            Themes.Length, DateFormats.Length, TimeZones.Length);
    }

    private static async Task EnsureFixedCatalogAsync<TEntity>(
        DbSet<TEntity> set,
        IEnumerable<TEntity> expectedItems,
        Func<TEntity, int> getId,
        Func<TEntity, TEntity, bool> equivalent,
        string catalogName,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var existingItems = await set.ToListAsync(cancellationToken);

        foreach (var expected in expectedItems)
        {
            var expectedId = getId(expected);
            var existing = existingItems.SingleOrDefault(item => getId(item) == expectedId);

            if (existing is null)
            {
                set.Add(expected);
                existingItems.Add(expected);
                continue;
            }

            if (!equivalent(existing, expected))
            {
                throw new InvalidOperationException(
                    $"El catálogo {catalogName} contiene un registro incompatible con el ID reservado {expectedId}.");
            }
        }
    }

    private static Task SynchronizeIdentitySequenceAsync(
        AppDbContext db,
        string tableName,
        CancellationToken cancellationToken)
    {
        // tableName only comes from the fixed allowlist above.
        var sql = $"""
            DO $sequence_sync$
            DECLARE identity_sequence regclass;
            BEGIN
                identity_sequence := pg_get_serial_sequence('"{tableName}"', 'Id')::regclass;
                IF identity_sequence IS NULL THEN
                    RAISE EXCEPTION 'No se encontró la secuencia de {tableName}.Id';
                END IF;
                PERFORM setval(
                    identity_sequence,
                    COALESCE((SELECT MAX("Id") FROM "{tableName}"), 1),
                    EXISTS(SELECT 1 FROM "{tableName}")
                );
            END;
            $sequence_sync$;
            """;

        return db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
    }
}
