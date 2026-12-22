using InventoryAPI.Services;

namespace InventoryAPI.Tests;

public sealed class SunatIssuerValidatorTests
{
    [Theory]
    [InlineData("10739680838", "10739680838")]
    [InlineData(" 10739680838 ", "10739680838")]
    public void ValidateAndNormalize_ReturnsElevenDigitRuc(string input, string expected)
    {
        Assert.Equal(expected, SunatIssuerValidator.ValidateAndNormalize(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1234567890")]
    [InlineData("123456789012")]
    [InlineData("1073968083A")]
    [InlineData("00000000000")]
    public void ValidateAndNormalize_RejectsInvalidRuc(string? input)
    {
        Assert.Throws<InvalidOperationException>(() => SunatIssuerValidator.ValidateAndNormalize(input));
    }
}
