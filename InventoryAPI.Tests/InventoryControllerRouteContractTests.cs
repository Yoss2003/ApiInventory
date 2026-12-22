using InventoryAPI.Controllers;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Tests;

public sealed class InventoryControllerRouteContractTests
{
    [Theory]
    [InlineData(nameof(InventoriesController.GetCompanySharedInventoryRecords), "/api/SharedInventories")]
    [InlineData(nameof(InventoriesController.GetSharedWithUsers), "/api/SharedInventories/inventory/{inventoryId:int}")]
    public void ConsolidatedController_PreservesLegacySharedInventoryRoutes(string actionName, string expectedRoute)
    {
        var action = typeof(InventoriesController).GetMethod(actionName);

        Assert.NotNull(action);
        var routes = action!.GetCustomAttributes(typeof(HttpGetAttribute), inherit: false)
            .Cast<HttpGetAttribute>()
            .Select(attribute => attribute.Template);

        Assert.Contains(expectedRoute, routes);
    }

    [Fact]
    public void SharedInventoriesController_IsRetiredAfterConsolidation()
    {
        var retiredController = typeof(InventoriesController).Assembly
            .GetType("InventoryAPI.Controllers.SharedInventoriesController");

        Assert.Null(retiredController);
    }
}
