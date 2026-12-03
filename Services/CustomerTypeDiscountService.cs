using System.Text.Json;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

public sealed class CustomerTypeDiscountService(AppDbContext db) : ICustomerTypeDiscountService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<List<CustomerTypeDiscountReadDto>> GetAsync(int companyId)
    {
        var settings = await db.CompanySettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.CompanyId == companyId);
        var stored = Deserialize(settings?.CustomerTypeDiscountsJson);
        return CustomerTypeCatalog.Labels
            .OrderBy(x => x.Value)
            .Select(item =>
            {
                var rule = stored.FirstOrDefault(x =>
                    x.CustomerType.Equals(item.Key, StringComparison.OrdinalIgnoreCase));
                return new CustomerTypeDiscountReadDto(
                    item.Key, item.Value, rule?.DiscountPercentage ?? 0m,
                    rule?.IsActive ?? false, rule?.ValidFrom, rule?.ValidUntil);
            }).ToList();
    }

    public async Task<ServiceResult> SaveAsync(
        int companyId, IReadOnlyCollection<CustomerTypeDiscountWriteDto> rules)
    {
        if (rules.Count != CustomerTypeCatalog.Labels.Count)
            return ServiceResult.BadRequest("Envía la configuración completa de tipos de cliente.");

        var normalized = new List<CustomerTypeDiscountWriteDto>();
        foreach (var rule in rules)
        {
            var type = rule.CustomerType?.Trim().ToLowerInvariant();
            if (!CustomerTypeCatalog.IsValid(type))
                return ServiceResult.BadRequest("Existe un tipo de cliente no válido.");
            if (rule.DiscountPercentage < 0m || rule.DiscountPercentage > 100m ||
                decimal.Round(rule.DiscountPercentage, 2, MidpointRounding.AwayFromZero) != rule.DiscountPercentage)
                return ServiceResult.BadRequest("Cada descuento debe estar entre 0 y 100 y tener máximo dos decimales.");
            if (rule.ValidFrom.HasValue && rule.ValidUntil.HasValue &&
                rule.ValidUntil.Value < rule.ValidFrom.Value)
                return ServiceResult.BadRequest("Una fecha de término es anterior a su fecha de inicio.");
            if (normalized.Any(x => x.CustomerType == type))
                return ServiceResult.BadRequest("No repitas tipos de cliente en la configuración.");
            normalized.Add(new CustomerTypeDiscountWriteDto
            {
                CustomerType = type!,
                DiscountPercentage = rule.DiscountPercentage,
                IsActive = rule.IsActive,
                ValidFrom = rule.ValidFrom,
                ValidUntil = rule.ValidUntil
            });
        }

        if (normalized.Count != CustomerTypeCatalog.Labels.Count ||
            CustomerTypeCatalog.Labels.Keys.Any(key => !normalized.Any(x => x.CustomerType == key)))
            return ServiceResult.BadRequest("La configuración debe incluir todos los tipos de cliente.");

        var settings = await db.CompanySettings
            .FirstOrDefaultAsync(x => x.CompanyId == companyId);
        if (settings is null)
        {
            settings = new CompanySettings { CompanyId = companyId };
            db.CompanySettings.Add(settings);
        }

        settings.CustomerTypeDiscountsJson = JsonSerializer.Serialize(normalized, JsonOptions);
        await db.SaveChangesAsync();
        return ServiceResult.Ok(await GetAsync(companyId));
    }

    public static List<CustomerTypeDiscountWriteDto> Deserialize(string? json) => DeserializeCore(json);

    private static List<CustomerTypeDiscountWriteDto> DeserializeCore(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<CustomerTypeDiscountWriteDto>>(json, JsonOptions) ?? [];
        }
        catch (JsonException) { return []; }
    }

    private static List<CustomerTypeDiscountWriteDto> Deserialize(string? json) => DeserializeCore(json);
}
