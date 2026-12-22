namespace InventoryAPI.Models;

/// <summary>
/// Configuración TOTP aislada por usuario y empresa.
/// Un usuario maestro puede mantener estados independientes en cada empresa.
/// </summary>
public sealed class UserTwoFactorSetting
{
    public int UserId { get; set; }
    public int CompanyId { get; set; }
    public string Secret { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
