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

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Other;
        var normalized = value.Trim();
        var byKey = Labels.Keys.FirstOrDefault(key =>
            key.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        if (byKey is not null) return byKey;

        var byLabel = Labels.FirstOrDefault(item =>
            item.Value.Equals(normalized, StringComparison.OrdinalIgnoreCase)).Key;
        if (byLabel is not null) return byLabel;

        var legacy = normalized.ToLowerInvariant();
        return legacy switch
        {
            "cliente frecuente" or "frecuente" => Frequent,
            "cliente vip" or "vip" => Vip,
            "por mayor" or "mayorista" => Wholesale,
            "distribuidora" or "distribuidor" => Distributor,
            "persona juridica" or "persona jurídica" or "empresa" => Business,
            "institucional" => Institutional,
            "normal" or "general" or "regular" => Regular,
            "otro" => Other,
            _ => Other
        };
    }
}
