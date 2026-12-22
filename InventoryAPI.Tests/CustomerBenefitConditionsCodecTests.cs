using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Services;

namespace InventoryAPI.Tests;

public sealed class CustomerBenefitConditionsCodecTests
{
    [Fact]
    public void LegacyTextCondition_IsReturnedAsInformationalNote()
    {
        const string legacy = "Solo válido para compras de fin de semana.";
        var (rules, notes) = CustomerBenefitConditionsCodec.Read(legacy);

        Assert.Null(rules);
        Assert.Equal(legacy, notes);
    }

    [Fact]
    public void StructuredConditions_RoundTripAllEligibilityCriteria()
    {
        var source = new CustomerBenefitRulesDto
        {
            MinimumPurchaseAmount = 150m,
            MinimumQuantity = 3m,
            CustomerTypes = ["vip", "frequent"],
            ArticleIds = [10, 20],
            CategoryIds = [4],
            BrandIds = [8],
            PaymentMethods = ["Yape", "Tarjeta"]
        };

        var stored = CustomerBenefitConditionsCodec.Write("Mostrar identificación del cliente.", source);
        var (rules, notes) = CustomerBenefitConditionsCodec.Read(stored);

        Assert.NotNull(rules);
        Assert.Equal(150m, rules.MinimumPurchaseAmount);
        Assert.Equal(3m, rules.MinimumQuantity);
        Assert.Equal(new[] { "vip", "frequent" }, rules.CustomerTypes);
        Assert.Equal(new[] { 10, 20 }, rules.ArticleIds);
        Assert.Equal(new[] { 4 }, rules.CategoryIds);
        Assert.Equal(new[] { 8 }, rules.BrandIds);
        Assert.Equal(new[] { "Yape", "Tarjeta" }, rules.PaymentMethods);
        Assert.Equal("Mostrar identificación del cliente.", notes);
    }

    [Theory]
    [InlineData("VIP", CustomerTypeCatalog.Vip)]
    [InlineData("Frecuente", CustomerTypeCatalog.Frequent)]
    [InlineData("Mayorista", CustomerTypeCatalog.Wholesale)]
    [InlineData("Distribuidor", CustomerTypeCatalog.Distributor)]
    [InlineData("Empresa", CustomerTypeCatalog.Business)]
    [InlineData("clasificación heredada desconocida", CustomerTypeCatalog.Other)]
    public void LegacyCustomerTypes_AreNormalized(string? source, string expected)
    {
        Assert.Equal(expected, CustomerTypeCatalog.Normalize(source));
    }
}
