using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models.Payments;

public sealed class SaveIzipayPaymentAccountRequest
{
    [Required]
    [RegularExpression("^(Sandbox|Production)$")]
    public string Environment { get; set; } = PaymentProviderEnvironment.Sandbox;

    [Required, StringLength(100, MinimumLength = 1)]
    public string MerchantCode { get; set; } = string.Empty;

    /// <summary>Objeto JSON definido por la documentación de afiliación del proveedor.</summary>
    [Required, StringLength(16384, MinimumLength = 2)]
    public string CredentialsJson { get; set; } = string.Empty;
}

public sealed record CompanyPaymentAccountReadDto(
    int Id,
    string ProviderCode,
    string Environment,
    string MerchantCode,
    string Status,
    bool CredentialsConfigured,
    DateTime CreatedAtUtc,
    DateTime? UpdatedAtUtc);
