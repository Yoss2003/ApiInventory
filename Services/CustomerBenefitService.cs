using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

public sealed class CustomerBenefitService(AppDbContext db) : ICustomerBenefitService
{
    private static CustomerBenefitReadDto ToReadDto(CustomerBenefit benefit)
    {
        var (rules, notes) = CustomerBenefitConditionsCodec.Read(benefit.Conditions);
        return new CustomerBenefitReadDto(
            benefit.Id, benefit.CustomerId, benefit.CompanyId, benefit.Name, benefit.BenefitType,
            benefit.Description, benefit.Value, notes, rules, benefit.ValidFrom, benefit.ValidUntil,
            benefit.IsActive, benefit.CreatedAtUtc);
    }

    private static string? Validate(CustomerBenefitWriteDto dto)
    {
        var type = dto.BenefitType?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(dto.Name))
            return "El nombre del beneficio es obligatorio.";
        if (string.IsNullOrWhiteSpace(type) || !CustomerBenefitTypes.All.Contains(type))
            return "Selecciona un tipo de beneficio válido.";
        if (dto.ValidFrom.HasValue && dto.ValidUntil.HasValue && dto.ValidUntil.Value < dto.ValidFrom.Value)
            return "La fecha de término no puede ser anterior al inicio.";
        if (type == CustomerBenefitTypes.PercentageDiscount && (!dto.Value.HasValue || dto.Value.Value <= 0 || dto.Value.Value > 100))
            return "El descuento porcentual debe estar entre 0 y 100.";
        if (type == CustomerBenefitTypes.FixedDiscount && (!dto.Value.HasValue || dto.Value.Value <= 0))
            return "El descuento fijo debe ser mayor que cero.";
        if (type == CustomerBenefitTypes.PreferentialPrice && (!dto.Value.HasValue || dto.Value.Value < 0))
            return "El precio preferencial debe ser cero o mayor.";
        if (CustomerBenefitTypes.IsMonetary(type) && dto.Value.HasValue &&
            decimal.Round(dto.Value.Value, 2, MidpointRounding.AwayFromZero) != dto.Value.Value)
            return "Los importes y porcentajes deben tener como máximo dos decimales.";

        var rules = dto.Rules;
        if (rules is not null)
        {
            if (rules.MinimumPurchaseAmount is <= 0m)
                return "El importe mínimo debe ser mayor que cero.";
            if (rules.MinimumQuantity is <= 0m)
                return "La cantidad mínima debe ser mayor que cero.";
            if (rules.CustomerTypes.Any(x => !CustomerTypeCatalog.IsValid(x)))
                return "La condición contiene un tipo de cliente no válido.";
            if (rules.ArticleIds.Any(x => x <= 0) || rules.CategoryIds.Any(x => x <= 0) || rules.BrandIds.Any(x => x <= 0))
                return "Las condiciones de artículos, categorías o marcas contienen identificadores no válidos.";
            if (rules.ArticleIds.Count > 100 || rules.CategoryIds.Count > 100 || rules.BrandIds.Count > 100 ||
                rules.CustomerTypes.Count > CustomerTypeCatalog.Labels.Count || rules.PaymentMethods.Count > 7)
                return "La cantidad de condiciones supera el límite permitido.";
            var paymentMethods = Enum.GetNames<PaymentType>();
            if (rules.PaymentMethods.Any(x => !paymentMethods.Contains(x, StringComparer.OrdinalIgnoreCase)))
                return "La condición contiene un método de pago no válido.";
        }
        return null;
    }

    private Task<bool> CustomerExistsAsync(int customerId, int companyId) =>
        db.Customers.AnyAsync(c => c.Id == customerId && c.CompanyId == companyId && c.IsActive);

    public async Task<List<CustomerBenefitReadDto>> GetByCustomerAsync(
        int customerId, int companyId, bool includeInactive = false)
    {
        if (!await CustomerExistsAsync(customerId, companyId)) return [];
        var query = db.CustomerBenefits.AsNoTracking()
            .Where(x => x.CustomerId == customerId && x.CompanyId == companyId);
        if (!includeInactive) query = query.Where(x => x.IsActive);
        return await query.OrderByDescending(x => x.CreatedAtUtc)
            .Select(x => new CustomerBenefitReadDto(
                x.Id, x.CustomerId, x.CompanyId, x.Name, x.BenefitType, x.Description,
                x.Value, x.Conditions, x.ValidFrom, x.ValidUntil, x.IsActive, x.CreatedAtUtc))
            .ToListAsync();
    }

    public async Task<ServiceResult> CreateAsync(int customerId, CustomerBenefitWriteDto dto, int companyId)
    {
        var error = Validate(dto);
        if (error is not null) return ServiceResult.BadRequest(error);
        if (!await CustomerExistsAsync(customerId, companyId))
            return ServiceResult.NotFound("Cliente no encontrado en esta empresa.");

        var benefit = new CustomerBenefit
        {
            CustomerId = customerId,
            CompanyId = companyId,
            Name = dto.Name.Trim(),
            BenefitType = dto.BenefitType.Trim().ToLowerInvariant(),
            Description = dto.Description?.Trim(),
            Value = dto.Value,
            Conditions = CustomerBenefitConditionsCodec.Write(dto.Conditions, dto.Rules),
            ValidFrom = dto.ValidFrom,
            ValidUntil = dto.ValidUntil,
            IsActive = dto.IsActive,
            CreatedAtUtc = DateTime.UtcNow
        };
        db.CustomerBenefits.Add(benefit);
        await db.SaveChangesAsync();
        return ServiceResult.Created(ToReadDto(benefit));
    }

    public async Task<ServiceResult> UpdateAsync(
        int customerId, int benefitId, CustomerBenefitWriteDto dto, int companyId)
    {
        var error = Validate(dto);
        if (error is not null) return ServiceResult.BadRequest(error);
        var benefit = await db.CustomerBenefits.FirstOrDefaultAsync(x =>
            x.Id == benefitId && x.CustomerId == customerId && x.CompanyId == companyId);
        if (benefit is null) return ServiceResult.NotFound();

        benefit.Name = dto.Name.Trim();
        benefit.BenefitType = dto.BenefitType.Trim().ToLowerInvariant();
        benefit.Description = dto.Description?.Trim();
        benefit.Value = dto.Value;
        benefit.Conditions = dto.Conditions?.Trim();
        benefit.ValidFrom = dto.ValidFrom;
        benefit.ValidUntil = dto.ValidUntil;
        benefit.IsActive = dto.IsActive;
        await db.SaveChangesAsync();
        return ServiceResult.NoContent();
    }

    public async Task<ServiceResult> DeleteAsync(int customerId, int benefitId, int companyId)
    {
        var benefit = await db.CustomerBenefits.FirstOrDefaultAsync(x =>
            x.Id == benefitId && x.CustomerId == customerId && x.CompanyId == companyId && x.IsActive);
        if (benefit is null) return ServiceResult.NotFound();
        benefit.IsActive = false;
        await db.SaveChangesAsync();
        return ServiceResult.NoContent();
    }

    public async Task<ServiceResult> GetPurchaseHistoryAsync(int customerId, int companyId)
    {
        var customerExists = await CustomerExistsAsync(customerId, companyId);
        if (!customerExists) return ServiceResult.NotFound("Cliente no encontrado en esta empresa.");

        var rows = await db.Sales.AsNoTracking()
            .Where(s => s.CustomerId == customerId && s.CompanyId == companyId)
            .OrderByDescending(s => s.SaleDate)
            .Select(s => new
            {
                s.Id,
                s.SaleDate,
                s.PaymentType,
                s.TotalAmount,
                AmountReceived = s.AmountReceived ?? 0m,
                s.CustomerName,
                BenefitName = s.BenefitUsages.OrderByDescending(x => x.AppliedAtUtc)
                    .Select(x => x.BenefitNameSnapshot).FirstOrDefault()
            })
            .ToListAsync();

        var history = rows.Select(s => new CustomerPurchaseHistoryReadDto(
            s.Id, s.SaleDate, s.PaymentType.ToString(), s.TotalAmount,
            s.AmountReceived, Math.Max(0m, s.TotalAmount - s.AmountReceived),
            s.CustomerName, s.BenefitName)).ToList();

        return ServiceResult.Ok(history);
    }
}
