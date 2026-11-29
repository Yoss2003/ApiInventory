using InventoryAPI.Controllers;
using InventoryAPI.Data;
using InventoryAPI.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class ArchitectureConventionTests
{
    [Fact]
    public void ApiControllers_MustInheritFromBaseApiController()
    {
        var controllerTypes = typeof(BaseApiController).Assembly.GetTypes()
            .Where(type =>
                type.IsClass &&
                !type.IsAbstract &&
                typeof(ControllerBase).IsAssignableFrom(type) &&
                type.Namespace == typeof(BaseApiController).Namespace)
            .ToArray();

        Assert.NotEmpty(controllerTypes);
        Assert.All(controllerTypes, type =>
            Assert.True(
                typeof(BaseApiController).IsAssignableFrom(type),
                $"{type.Name} debe heredar de BaseApiController."));
    }

    [Fact]
    public void ApiControllers_MustNotDependDirectlyOnEntityFramework()
    {
        var controllerTypes = typeof(BaseApiController).Assembly.GetTypes()
            .Where(type =>
                type.IsClass &&
                !type.IsAbstract &&
                typeof(ControllerBase).IsAssignableFrom(type) &&
                type.Namespace == typeof(BaseApiController).Namespace);

        var forbiddenDependencies = controllerTypes
            .SelectMany(type => type.GetConstructors()
                .SelectMany(constructor => constructor.GetParameters())
                .Select(parameter => new
                {
                    Controller = type.Name,
                    Dependency = parameter.ParameterType
                }))
            .Where(item =>
                typeof(DbContext).IsAssignableFrom(item.Dependency) ||
                item.Dependency == typeof(AppDbContext))
            .ToArray();

        Assert.True(
            forbiddenDependencies.Length == 0,
            "Los controladores no deben inyectar DbContext: " +
            string.Join(", ", forbiddenDependencies.Select(x => $"{x.Controller} -> {x.Dependency.Name}")));
    }

    [Fact]
    public void UnknownServiceResultStatus_MustNotReturnSuccess()
    {
        var controller = new TestableController();
        var result = controller.Map(new ServiceResult((ServiceStatus)int.MaxValue));

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, response.StatusCode);
    }

    private sealed class TestableController : BaseApiController
    {
        public IActionResult Map(ServiceResult result) => FromServiceResult(result);
    }
}
