using InventoryAPI.Models;

namespace InventoryAPI.Tests;

public sealed class TimestampDefaultsTests
{
    [Fact]
    public void CompanyRegistrationDate_DefaultsToUtc()
    {
        Assert.Equal(DateTimeKind.Utc, new Company().RegistrationDate.Kind);
    }

    [Fact]
    public void UserCreatedAt_DefaultsToUtc()
    {
        Assert.Equal(DateTimeKind.Utc, new User().CreatedAt!.Value.Kind);
    }

    [Fact]
    public void ArticleDetailsRegistrationDate_DefaultsToUtc()
    {
        Assert.Equal(DateTimeKind.Utc, new ArticleDetails().RegistrationDate.Kind);
    }

    [Fact]
    public void SharedInventorySharedDate_DefaultsToUtc()
    {
        Assert.Equal(DateTimeKind.Utc, new SharedInventory().SharedDate.Kind);
    }
}
