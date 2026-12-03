namespace InventoryAPI.Models;

public static class CustomerTypeCatalog
{
    public const string Regular = "regular";
    public const string Frequent = "frequent";
    public const string Vip = "vip";
    public const string Wholesale = "wholesale";
    public const string Distributor = "distributor";
    public const string Business = "business";
    public const string Institutional = "institutional";
    public const string Other = "other";

    public static readonly IReadOnlyDictionary<string, string> Labels =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Regular] = "Regular",
            [Frequent] = "Frecuente",
            [Vip] = "VIP",
            [Wholesale] = "Mayorista",
            [Distributor] = "Distribuidor",
            [Business] = "Empresa",
            [Institutional] = "Institucional",
            [Other] = "Otro"
        };

    public static bool IsValid(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Labels.ContainsKey(value.Trim());

    public static string Normalize(string? value) =>
        IsValid(value) ? value!.Trim().ToLowerInvariant() : Other;
}
