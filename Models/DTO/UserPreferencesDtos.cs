namespace InventoryAPI.Models.DTO;

public sealed record UserPreferencesDto(
    int? LanguageId,
    int? ThemeId,
    int? NotificationId,
    bool ShowThumbnails,
    bool CompactView,
    bool ReduceMotion);

public sealed class UserPreferencesWriteDto
{
    public int? LanguageId { get; set; }
    public int? ThemeId { get; set; }
    public int? NotificationId { get; set; }
    public bool? ShowThumbnails { get; set; }
    public bool? CompactView { get; set; }
    public bool? ReduceMotion { get; set; }
}
