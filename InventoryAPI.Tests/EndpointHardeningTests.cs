using InventoryAPI.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using System.Reflection;

namespace InventoryAPI.Tests;

public sealed class EndpointHardeningTests
{
    [Fact]
    public void PasswordRecoveryCompletion_RequiresAuthenticationRateLimitPolicy()
    {
        var method = typeof(PasswordRecoveryController).GetMethod(nameof(PasswordRecoveryController.Complete));
        Assert.NotNull(method);
        var attribute = method!.GetCustomAttribute<EnableRateLimitingAttribute>();
        Assert.NotNull(attribute);
        Assert.Equal("auth", attribute!.PolicyName);
    }

    [Fact]
    public void LegacyRucConsultation_UsesExternalRateLimitPolicy()
    {
        var method = typeof(ConsultasController).GetMethod(nameof(ConsultasController.Ruc));
        Assert.NotNull(method);
        var attribute = method!.GetCustomAttribute<EnableRateLimitingAttribute>();
        Assert.NotNull(attribute);
        Assert.Equal("external", attribute!.PolicyName);
    }

    [Fact]
    public void SensitiveUserOperations_UseAuthenticationRateLimitPolicy()
    {
        AssertRateLimited(typeof(UsersController), nameof(UsersController.Enable2FA));
        AssertRateLimited(typeof(EmailController), nameof(EmailController.Test));
    }

    [Fact]
    public void EmailDiagnostic_InheritsAuthenticationRequirement()
    {
        var authorization = typeof(EmailController).BaseType?
            .GetCustomAttribute<AuthorizeAttribute>();

        Assert.NotNull(authorization);
    }

    [Fact]
    public void TenantSuppliedSmtpEndpoints_AreNoLongerExposed()
    {
        Assert.Null(typeof(UsersController).GetMethod("TestEmailConfiguration"));
        Assert.Null(typeof(CompanySettingsController).GetMethod("TestSmtp"));
    }

    private static void AssertRateLimited(Type controller, string methodName)
    {
        var method = controller.GetMethod(methodName);
        Assert.NotNull(method);
        var attribute = method!.GetCustomAttribute<EnableRateLimitingAttribute>();
        Assert.NotNull(attribute);
        Assert.Equal("auth", attribute!.PolicyName);
    }
}
