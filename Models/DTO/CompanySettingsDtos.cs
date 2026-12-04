namespace InventoryAPI.Models.DTO;

public sealed record CompanySettingsReadDto(
    int CompanyId,
    bool ApplyLateFee,
    float? LateFeePercentage,
    int? GraceDays,
    int? DateFormatId,
    int? TimeZoneId,
    string? QrBilletera,
    string ConfigurationSource,
    int LegacyProfileCount,
    bool RequiresLegacyReview);

public sealed class CompanySettingsWriteDto
{
    public bool ApplyLateFee { get; set; }
    public float? LateFeePercentage { get; set; }
    public int? GraceDays { get; set; }
    public int? DateFormatId { get; set; }
    public int? TimeZoneId { get; set; }
    public string? QrBilletera { get; set; }
}

/// <summary>Contenido QR que los usuarios autenticados de la empresa pueden mostrar en el POS.</summary>
public sealed record CompanyWalletQrDto(string? QrBilletera);

/// <summary>Configuración financiera propia de una empresa.</summary>
public sealed record CompanyLateFeeSettings(
    bool ApplyLateFee,
    float? LateFeePercentage,
    int? GraceDays);

/// <summary>Configuración regional no sensible compartida por los usuarios de una empresa.</summary>
public sealed record CompanyRegionalSettingsDto(
    int CompanyId,
    int? DateFormatId,
    int? TimeZoneId);
