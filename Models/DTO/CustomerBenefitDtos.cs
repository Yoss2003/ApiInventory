using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models.DTO;

public sealed record CustomerBenefitReadDto(
    int Id,
    int CustomerId,
    int CompanyId,
    string Name,
    string BenefitType,
    string? Description,
    decimal? Value,
    string? Conditions,
    CustomerBenefitRulesDto? Rules,
    DateOnly? ValidFrom,
    DateOnly? ValidUntil,
    bool IsActive,
    DateTime CreatedAtUtc);

public sealed class CustomerBenefitWriteDto
{
    [Required, StringLength(150)]
    public string Name { get; set; } = string.Empty;

    [Required, StringLength(40)]
    public string BenefitType { get; set; } = CustomerBenefitTypes.Other;

    [StringLength(1000)]
    public string? Description { get; set; }

    [Range(0, double.MaxValue)]
    public decimal? Value { get; set; }

    [StringLength(1000)]
    public string? Conditions { get; set; }

    public CustomerBenefitRulesDto? Rules { get; set; }

    public DateOnly? ValidFrom { get; set; }
    public DateOnly? ValidUntil { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed record CustomerPurchaseHistoryReadDto(
    int SaleId,
    DateTime SaleDate,
    string PaymentType,
    decimal TotalAmount,
    decimal AmountReceived,
    decimal Balance,
    string? CustomerName,
    string? BenefitName);


public sealed class CustomerBenefitRulesDto
{
    [Range(0, 1000000000)]
    public decimal? MinimumPurchaseAmount { get; set; }

    [Range(0, 1000000)]
    public decimal? MinimumQuantity { get; set; }

    public List<string> CustomerTypes { get; set; } = [];
    public List<int> ArticleIds { get; set; } = [];
    public List<int> CategoryIds { get; set; } = [];
    public List<int> BrandIds { get; set; } = [];
    public List<string> PaymentMethods { get; set; } = [];
}
