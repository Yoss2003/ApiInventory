using System.ComponentModel.DataAnnotations;

namespace InventoryAPI.Models;

public sealed class UserPreference
{
    [Key]
    public int Id { get; set; }

    public int UserId { get; set; }
    public int CompanyId { get; set; }

    public int? LanguageId { get; set; }
    public int? ThemeId { get; set; }
    public int? NotificationId { get; set; }
    public int? DateFormatId { get; set; }
    public int? TimeZoneId { get; set; }

    public bool ShowThumbnails { get; set; } = true;
    public bool CompactView { get; set; }
}
