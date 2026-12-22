using System.Text.Json.Serialization;

namespace InventoryAPI.Models;

/// <summary>Snapshot inmutable del beneficio utilizado en una venta.</summary>
public sealed class SaleCustomerBenefitUsage
{
    public int Id { get; set; }
    public int SaleId { get; set; }
    [JsonIgnore] public Sale? Sale { get; set; }
    public int CustomerId { get; set; }
    [JsonIgnore] public Customer? Customer { get; set; }
    public int? CustomerBenefitId { get; set; }
    [JsonIgnore] public CustomerBenefit? CustomerBenefit { get; set; }
    public int CompanyId { get; set; }
    public string BenefitNameSnapshot { get; set; } = string.Empty;
    public string BenefitTypeSnapshot { get; set; } = string.Empty;
    public string? BenefitDescriptionSnapshot { get; set; }
    public decimal? BenefitValueSnapshot { get; set; }
    public decimal DiscountAmount { get; set; }
    public DateTime AppliedAtUtc { get; set; } = DateTime.UtcNow;
}
