using InventoryAPI.Data;
using InventoryAPI.Models.Payments;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class PaymentPersistenceModelTests
{
    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=omni_stock_payment_model;Username=postgres;Password=postgres")
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public void Payment_order_migration_is_discoverable()
    {
        using var context = CreateContext();

        Assert.Contains("20261204050000_PaymentOrdersAndReservations", context.Database.GetMigrations());
    }

    [Fact]
    public void Payment_entities_are_mapped_to_the_expected_tables()
    {
        using var context = CreateContext();

        Assert.Equal("CompanyPaymentAccounts", context.Model.FindEntityType(typeof(CompanyPaymentAccount))?.GetTableName());
        Assert.Equal("PaymentOrders", context.Model.FindEntityType(typeof(PaymentOrder))?.GetTableName());
        Assert.Equal("PaymentOrderItems", context.Model.FindEntityType(typeof(PaymentOrderItem))?.GetTableName());
        Assert.Equal("PaymentAttempts", context.Model.FindEntityType(typeof(PaymentAttempt))?.GetTableName());
        Assert.Equal("InventoryReservations", context.Model.FindEntityType(typeof(InventoryReservation))?.GetTableName());
    }

    [Fact]
    public void Payment_orders_are_idempotent_per_company_and_keep_a_unique_public_identifier()
    {
        using var context = CreateContext();
        var entity = context.Model.FindEntityType(typeof(PaymentOrder))!;

        var idempotency = entity.GetIndexes().Single(index =>
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(PaymentOrder.CompanyId), nameof(PaymentOrder.IdempotencyKey)]));

        var publicId = entity.GetIndexes().Single(index =>
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(PaymentOrder.PublicId)]));

        Assert.True(idempotency.IsUnique);
        Assert.True(publicId.IsUnique);
        Assert.Equal("jsonb", entity.FindProperty(nameof(PaymentOrder.SaleSnapshotJson))?.GetColumnType());
        Assert.Equal((int?)0, entity.FindProperty(nameof(PaymentOrder.Version))?.GetDefaultValue() as int?);
    }

    [Fact]
    public void Active_serialized_units_can_only_have_one_payment_reservation()
    {
        using var context = CreateContext();
        var entity = context.Model.FindEntityType(typeof(InventoryReservation))!;

        var reservationIndex = entity.GetIndexes().Single(index =>
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(InventoryReservation.ArticleDetailId)]));

        Assert.True(reservationIndex.IsUnique);
        Assert.Equal("\"Status\" = 'Active' AND \"ArticleDetailId\" IS NOT NULL", reservationIndex.GetFilter());
    }

    [Fact]
    public void Provider_credentials_are_persisted_in_a_non_limited_text_column()
    {
        using var context = CreateContext();
        var entity = context.Model.FindEntityType(typeof(CompanyPaymentAccount))!;

        Assert.Equal("text", entity.FindProperty(nameof(CompanyPaymentAccount.ProtectedCredentials))?.GetColumnType());
        Assert.True(entity.GetIndexes().Any(index =>
            index.IsUnique &&
            index.Properties.Select(property => property.Name)
                .SequenceEqual([
                    nameof(CompanyPaymentAccount.CompanyId),
                    nameof(CompanyPaymentAccount.ProviderCode),
                    nameof(CompanyPaymentAccount.Environment)
                ])));
    }

    [Fact]
    public void Payment_attempts_are_idempotent_and_unique_per_order_attempt_number()
    {
        using var context = CreateContext();
        var entity = context.Model.FindEntityType(typeof(PaymentAttempt))!;

        Assert.True(entity.GetIndexes().Any(index =>
            index.IsUnique &&
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(PaymentAttempt.CompanyId), nameof(PaymentAttempt.IdempotencyKey)])));

        Assert.True(entity.GetIndexes().Any(index =>
            index.IsUnique &&
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(PaymentAttempt.PaymentOrderId), nameof(PaymentAttempt.AttemptNumber)])));

        Assert.Equal("jsonb", entity.FindProperty(nameof(PaymentAttempt.ProviderResponseJson))?.GetColumnType());
    }
}
