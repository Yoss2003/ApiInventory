namespace InventoryAPI.Services.ImportExport;

/// <summary>
/// Escapes untrusted text before it is written to an Excel cell.
/// Numeric values must be written as numeric cell values and must not pass through this method.
/// </summary>
public static class ExcelSanitizer
{
    private static readonly char[] FormulaPrefixes = ['=', '+', '-', '@'];

    public static string? SanitizeText(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value;

        var firstNonWhitespace = value.FirstOrDefault(character => !char.IsWhiteSpace(character));
        if (firstNonWhitespace == default || !FormulaPrefixes.Contains(firstNonWhitespace))
            return value;

        // The apostrophe forces Excel to treat the content as text, including when
        // a formula prefix is preceded by spaces, tabs or line breaks.
        return $"'{value}";
    }
}
