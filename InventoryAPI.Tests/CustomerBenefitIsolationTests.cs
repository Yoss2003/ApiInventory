using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class CustomerBenefitIsolationTests
{
    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task BenefitOperations_EnforceCustomerAndCompanyScope()
    {
        await using var db = CreateContext();
        var customer = new Customer
        {
            Id = 101,
            CompanyId = 1,
            Name = "Cliente de Empresa 1",
            IsActive = true
        };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();

        var service = new CustomerBenefitService(db);
        var request = new CustomerBenefitWriteDto
        {
            Name = "Descuento frecuente",
            BenefitType = CustomerBenefitTypes.PercentageDiscount,
            Value = 10m,
            IsActive = true
        };

        var create = await service.CreateAsync(customer.Id, request, companyId: 1);
        Assert.Equal(ServiceStatus.Created, create.Status);

        var created = Assert.IsType<CustomerBenefitReadDto>(create.Payload);
        Assert.Equal(customer.Id, created.CustomerId);
        Assert.Equal(1, created.CompanyId);

        var sameCompanyBenefits = await service.GetByCustomerAsync(customer.Id, companyId: 1);
        Assert.Single(sameCompanyBenefits);
        Assert.Empty(await service.GetByCustomerAsync(customer.Id, companyId: 2));

        var foreignCreate = await service.CreateAsync(customer.Id, request, companyId: 2);
        Assert.Equal(ServiceStatus.NotFound, foreignCreate.Status);

        var foreignUpdate = await service.UpdateAsync(customer.Id, created.Id, request, companyId: 2);
        Assert.Equal(ServiceStatus.NotFound, foreignUpdate.Status);

        var foreignDelete = await service.DeleteAsync(customer.Id, created.Id, companyId: 2);
        Assert.Equal(ServiceStatus.NotFound, foreignDelete.Status);

        var stillActive = await db.CustomerBenefits.AsNoTracking().SingleAsync(x => x.Id == created.Id);
        Assert.True(stillActive.IsActive);
    }
}
