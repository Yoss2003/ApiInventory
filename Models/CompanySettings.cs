using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models;

/// <summary>Configuración compartida por todos los usuarios de una empresa.</summary>
public sealed class CompanySettings
{
    [Key]
    public int Id { get; set; }

    public int CompanyId { get; set; }

    public int? DateFormatId { get; set; }
    public int? TimeZoneId { get; set; }

    public bool ApplyLateFee { get; set; }
    public float? LateFeePercentage { get; set; }
    public int? GraceDays { get; set; }

    public string? QrBilletera { get; set; }

    /// <summary>Descuentos por tipo de cliente configurados para toda la empresa.</summary>
    public string? CustomerTypeDiscountsJson { get; set; }
}
