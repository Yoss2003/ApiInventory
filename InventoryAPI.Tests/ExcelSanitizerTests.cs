using InventoryAPI.Services.ImportExport;

namespace InventoryAPI.Tests;

public sealed class ExcelSanitizerTests
{
    [Theory]
    [InlineData("=HYPERLINK(\"https://example.invalid\")", "'=HYPERLINK(\"https://example.invalid\")")]
    [InlineData("+SUM(A1:A2)", "'+SUM(A1:A2)")]
    [InlineData("-1+2", "'-1+2")]
    [InlineData("@SUM(A1:A2)", "'@SUM(A1:A2)")]
    [InlineData("  =1+1", "'  =1+1")]
    [InlineData("\t@SUM(A1:A2)", "'\t@SUM(A1:A2)")]
    public void SanitizeText_PrefixesPotentialFormulaText(string input, string expected)
    {
        Assert.Equal(expected, ExcelSanitizer.SanitizeText(input));
    }

    [Theory]
    [InlineData("Taladro inalámbrico")]
    [InlineData("RUC 20123456789")]
    [InlineData("Serie-001")]
    [InlineData("")]
    public void SanitizeText_LeavesOrdinaryTextUnchanged(string input)
    {
        Assert.Equal(input, ExcelSanitizer.SanitizeText(input));
    }

    [Fact]
    public void SanitizeText_PreservesNull()
    {
        Assert.Null(ExcelSanitizer.SanitizeText(null));
    }
}
