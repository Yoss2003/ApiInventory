using System.Text.Json;
using InventoryAPI.Models.DTO;

namespace InventoryAPI.Services;

/// <summary>
/// Stores structured eligibility rules and optional legacy notes in the existing
/// Conditions column. Plain-text values from older records are kept as notes and
/// are never interpreted as executable rules.
/// </summary>
public static class CustomerBenefitConditionsCodec
{
    private sealed class Envelope
    {
        public int Version { get; set; } = 1;
        public string? Notes { get; set; }
        public CustomerBenefitRulesDto? Rules { get; set; }
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static (CustomerBenefitRulesDto? Rules, string? Notes) Read(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return (null, null);
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(stored, Options);
            if (envelope is { Version: 1 })
            {
                if (envelope.Rules is { } rules)
                {
                    rules.CustomerTypes ??= [];
                    rules.ArticleIds ??= [];
                    rules.CategoryIds ??= [];
                    rules.BrandIds ??= [];
                    rules.PaymentMethods ??= [];
                }
                return (envelope.Rules, envelope.Notes);
            }
        }
        catch (JsonException) { }

        // Backward compatibility for pre-rule plain-text conditions.
        return (null, stored);
    }

    public static string? Write(string? notes, CustomerBenefitRulesDto? rules)
    {
        var cleanNotes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        var hasRules = rules is not null &&
            (rules.MinimumPurchaseAmount.HasValue ||
             rules.MinimumQuantity.HasValue ||
             rules.CustomerTypes.Count > 0 ||
             rules.ArticleIds.Count > 0 || rules.CategoryIds.Count > 0 ||
             rules.BrandIds.Count > 0 || rules.PaymentMethods.Count > 0);

        if (!hasRules && cleanNotes is null) return null;
        return JsonSerializer.Serialize(new Envelope
        {
            Version = 1,
            Notes = cleanNotes,
            Rules = hasRules ? rules : null
        }, Options);
    }
}
