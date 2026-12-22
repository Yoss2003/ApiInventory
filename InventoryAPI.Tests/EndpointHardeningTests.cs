using InventoryAPI.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.ComponentModel.DataAnnotations;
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

    [Fact]
    public void EnableTwoFactor_UsesJsonCodeDtoAndRejectsMalformedCodes()
    {
        var method = typeof(UsersController).GetMethod(nameof(UsersController.Enable2FA));
        Assert.NotNull(method);

        var requestParameter = method!.GetParameters()[1];
        Assert.Equal(typeof(UsersController.TwoFactorEnableDto), requestParameter.ParameterType);
        Assert.NotNull(requestParameter.GetCustomAttribute<FromBodyAttribute>());

        var validRequest = new UsersController.TwoFactorEnableDto { Code = "123456" };
        Assert.True(Validator.TryValidateObject(
            validRequest, new ValidationContext(validRequest), new List<ValidationResult>(), validateAllProperties: true));

        var invalidRequest = new UsersController.TwoFactorEnableDto { Code = "12A45" };
        Assert.False(Validator.TryValidateObject(
            invalidRequest, new ValidationContext(invalidRequest), new List<ValidationResult>(), validateAllProperties: true));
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
