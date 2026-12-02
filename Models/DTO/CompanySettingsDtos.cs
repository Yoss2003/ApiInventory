using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models.DTO;

public sealed record CompanySettingsReadDto(
    int CompanyId,
    bool ApplyLateFee,
    float? LateFeePercentage,
    int? GraceDays,
    int? DateFormatId,
    int? TimeZoneId,
    string? SmtpEmail,
    bool HasSmtpPassword,
    string? SmtpApproverEmail,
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

    [EmailAddress]
    [MaxLength(254)]
    public string? SmtpEmail { get; set; }

    [MaxLength(1024)]
    public string? SmtpPassword { get; set; }

    [EmailAddress]
    [MaxLength(254)]
    public string? SmtpApproverEmail { get; set; }

    public string? QrBilletera { get; set; }

    // null/false + SmtpPassword vacío conserva la contraseña existente.
    // true elimina explícitamente la contraseña almacenada.
    public bool ClearSmtpPassword { get; set; }
}

/// <summary>Credenciales de uso interno; nunca se devuelve desde un controlador.</summary>
public sealed record CompanySmtpCredentials(
    string Email,
    string Password,
    string? ApproverEmail);

public sealed record CompanyLateFeeSettings(
    bool ApplyLateFee,
    float? LateFeePercentage,
    int? GraceDays);

public sealed class CompanySmtpTestRequest
{
    [Required]
    [EmailAddress]
    [MaxLength(254)]
    public string Email { get; set; } = string.Empty;

    [Required]
    [MaxLength(1024)]
    public string Password { get; set; } = string.Empty;
}

/// <summary>Configuración regional no sensible compartida por los usuarios de una empresa.</summary>
public sealed record CompanyRegionalSettingsDto(
    int CompanyId,
    int? DateFormatId,
    int? TimeZoneId);
