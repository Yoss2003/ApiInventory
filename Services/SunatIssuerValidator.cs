namespace InventoryAPI.Services;

/// <summary>Validates and normalizes the Peruvian tax identifier used as SUNAT issuer.</summary>
public static class SunatIssuerValidator
{
    public static string ValidateAndNormalize(string? ruc)
    {
        var normalized = ruc?.Trim();
        if (normalized is null || normalized.Length != 11 ||
            normalized.Any(character => character < '0' || character > '9') ||
            normalized == "00000000000")
        {
            throw new InvalidOperationException(
                "El RUC emisor de la empresa no es válido. Configura un RUC peruano de 11 dígitos distinto de 00000000000 antes de emitir comprobantes SUNAT.");
        }

        return normalized;
    }
}
