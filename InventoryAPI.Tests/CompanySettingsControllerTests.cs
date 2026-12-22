using System.Security.Claims;
using InventoryAPI.Controllers;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class CompanySettingsControllerTests
{
    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static CompanySettingsController CreateController(AppDbContext db, int? companyId, int? userId)
    {
        var claims = new List<Claim>();
        if (companyId.HasValue) claims.Add(new Claim("CompanyId", companyId.Value.ToString()));
        if (userId.HasValue) claims.Add(new Claim("UserId", userId.Value.ToString()));

        var controller = new CompanySettingsController(
            new CompanySettingsService(db),
            new InventoryAccessPolicy(db));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"))
            }
        };
        return controller;
    }

    [Fact]
    public async Task GetWalletQr_ReturnsOnlyQrForAuthenticatedCompany()
    {
        await using var db = CreateContext();
        db.Companies.AddRange(
            new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" },
            new Company { Id = 8, BusinessName = "Empresa 8", Ruc = "20222222222" });
        db.CompanySettings.AddRange(
            new CompanySettings { CompanyId = 7, QrBilletera = "qr-empresa-7", ApplyLateFee = true, GraceDays = 8 },
            new CompanySettings { CompanyId = 8, QrBilletera = "qr-empresa-8" });
        await db.SaveChangesAsync();

        var result = await CreateController(db, companyId: 7, userId: 70).GetWalletQr();

        var response = Assert.IsType<OkObjectResult>(result);
        var payload = Assert.IsType<CompanyWalletQrDto>(response.Value);
        Assert.Equal("qr-empresa-7", payload.QrBilletera);
        Assert.Equal(
            new[] { "QrBilletera" },
            typeof(CompanyWalletQrDto).GetProperties().Select(property => property.Name).ToArray());
    }

    [Fact]
    public async Task GetWalletQr_RejectsSessionWithoutCompanyOrUserScope()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        await db.SaveChangesAsync();

        var result = await CreateController(db, companyId: 7, userId: null).GetWalletQr();

        Assert.IsType<UnauthorizedResult>(result);
    }

    [Fact]
    public async Task GetWalletQr_ReturnsNotFoundForUnknownSessionCompany()
    {
        await using var db = CreateContext();

        var result = await CreateController(db, companyId: 999, userId: 70).GetWalletQr();

        Assert.IsType<NotFoundResult>(result);
    }
}
