using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace InventoryAPI.Models;

public static class CustomerBenefitTypes
{
    public const string PercentageDiscount = "percentage_discount";
    public const string FixedDiscount = "fixed_discount";
    public const string PreferentialPrice = "preferential_price";
    public const string CreditTerms = "credit_terms";
    public const string FreeItem = "free_item";
    public const string Priority = "priority";
    public const string Delivery = "delivery";
    public const string Points = "points";
    public const string Other = "other";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        PercentageDiscount, FixedDiscount, PreferentialPrice,
        CreditTerms, FreeItem, Priority, Delivery, Points, Other
    };

    public static bool IsMonetary(string type) =>
        type.Equals(PercentageDiscount, StringComparison.OrdinalIgnoreCase) ||
        type.Equals(FixedDiscount, StringComparison.OrdinalIgnoreCase) ||
        type.Equals(PreferentialPrice, StringComparison.OrdinalIgnoreCase);
}

public sealed class CustomerBenefit
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    [JsonIgnore] public Customer? Customer { get; set; }
    public int CompanyId { get; set; }

    [Required, StringLength(150)]
    public string Name { get; set; } = string.Empty;

    [Required, StringLength(40)]
    public string BenefitType { get; set; } = CustomerBenefitTypes.Other;

    [StringLength(1000)]
    public string? Description { get; set; }

    public decimal? Value { get; set; }

    [StringLength(1000)]
    public string? Conditions { get; set; }

    public DateOnly? ValidFrom { get; set; }
    public DateOnly? ValidUntil { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    [JsonIgnore] public ICollection<SaleCustomerBenefitUsage> Usages { get; set; } = new List<SaleCustomerBenefitUsage>();
}
