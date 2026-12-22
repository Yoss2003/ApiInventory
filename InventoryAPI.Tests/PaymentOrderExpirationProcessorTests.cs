using InventoryAPI.Data;
using InventoryAPI.Models.Payments;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class PaymentOrderExpirationProcessorTests
{
    [Fact]
    public async Task ProcessBatchAsync_releases_only_expired_orders_without_unresolved_attempts()
    {
        await using var db = CreateDatabase();
        var now = DateTime.UtcNow;

        db.PaymentOrders.AddRange(
            CreateOrder(1, PaymentOrderStatus.AwaitingPayment, now.AddMinutes(-10)),
            CreateOrder(2, PaymentOrderStatus.AwaitingPayment, now.AddMinutes(-9)),
            CreateOrder(3, PaymentOrderStatus.AwaitingPayment, now.AddMinutes(-8)),
            CreateOrder(4, PaymentOrderStatus.AwaitingPayment, now.AddMinutes(-7)),
            CreateOrder(5, PaymentOrderStatus.AwaitingPayment, now.AddMinutes(-6)),
            CreateOrder(6, PaymentOrderStatus.AwaitingPayment, now.AddMinutes(5)),
            CreateOrder(7, PaymentOrderStatus.Paid, now.AddMinutes(-5)),
            CreateOrder(8, PaymentOrderStatus.Created, now.AddMinutes(-4)));

        db.PaymentAttempts.AddRange(
            CreateAttempt(201, 1, PaymentAttemptStatus.Created),
            CreateAttempt(202, 2, PaymentAttemptStatus.Rejected),
            CreateAttempt(203, 3, PaymentAttemptStatus.Pending),
            CreateAttempt(204, 4, PaymentAttemptStatus.Approved),
            CreateAttempt(205, 5, PaymentAttemptStatus.ReviewRequired));
        await db.SaveChangesAsync();

        var reservations = new RecordingReservationService();
        var processor = new PaymentOrderExpirationProcessor(db, reservations);

        var result = await processor.ProcessBatchAsync();

        Assert.Equal(2, result.ExaminedCount);
        Assert.Equal(2, result.ReleasedCount);
        Assert.Equal(0, result.DeferredCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(
            new[] { 1, 2 },
            reservations.ReleaseCalls.Select(call => call.PaymentOrderId).ToArray());
        Assert.All(
            reservations.ReleaseCalls,
            call => Assert.Equal(PaymentOrderStatus.Expired, call.TerminalStatus));
    }

    [Fact]
    public async Task ProcessBatchAsync_does_not_release_an_expired_order_with_a_pending_attempt()
    {
        await using var db = CreateDatabase();
        var order = CreateOrder(
            1,
            PaymentOrderStatus.AwaitingPayment,
            DateTime.UtcNow.AddMinutes(-10));
        db.PaymentOrders.Add(order);
        db.PaymentAttempts.Add(CreateAttempt(201, 1, PaymentAttemptStatus.Pending));
        await db.SaveChangesAsync();

        var reservations = new RecordingReservationService();
        var processor = new PaymentOrderExpirationProcessor(db, reservations);

        var result = await processor.ProcessBatchAsync();

        Assert.Equal(0, result.ExaminedCount);
        Assert.Empty(reservations.ReleaseCalls);
        Assert.Equal(
            PaymentOrderStatus.AwaitingPayment,
            (await db.PaymentOrders.SingleAsync()).Status);
    }

    private static AppDbContext CreateDatabase()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new AppDbContext(options);
    }

    private static PaymentOrder CreateOrder(int id, string status, DateTime expiresAtUtc) =>
        new()
        {
            Id = id,
            PublicId = Guid.NewGuid(),
            CompanyId = 1,
            CreatedByUserId = 10,
            IdempotencyKey = Guid.NewGuid(),
            Amount = 25m,
            Currency = "PEN",
            Status = status,
            SaleSnapshotJson = "{}",
            CreatedAtUtc = DateTime.UtcNow.AddHours(-1),
            ExpiresAtUtc = expiresAtUtc
        };

    private static PaymentAttempt CreateAttempt(int id, int orderId, string status) =>
        new()
        {
            Id = id,
            PaymentOrderId = orderId,
            CompanyId = 1,
            CompanyPaymentAccountId = 500,
            ProviderCode = PaymentProviderCodes.Izipay,
            AttemptNumber = 1,
            IdempotencyKey = Guid.NewGuid(),
            Status = status,
            Amount = 25m,
            Currency = "PEN",
            CreatedAtUtc = DateTime.UtcNow.AddMinutes(-20)
        };

    private sealed class RecordingReservationService : IInventoryReservationService
    {
        public List<(int PaymentOrderId, int CompanyId, string TerminalStatus)> ReleaseCalls { get; } = [];

        public Task<ServiceResult> ReleaseAsync(
            int paymentOrderId,
            int companyId,
            string terminalOrderStatus,
            CancellationToken cancellationToken = default)
        {
            ReleaseCalls.Add((paymentOrderId, companyId, terminalOrderStatus));
            return Task.FromResult(ServiceResult.Ok());
        }

        public Task<ServiceResult> ReserveAsync(
            int paymentOrderId,
            int companyId,
            int userId,
            bool isDeveloper,
            DateTime expiresAtUtc,
            IReadOnlyCollection<SerializedReservationSelection>? serializedUnits = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ServiceResult> ConsumeAsync(
            int paymentOrderId,
            int companyId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<decimal?> GetAvailableQuantityAsync(
            int articleId,
            int companyId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyCollection<int>> GetActiveReservedUnitIdsAsync(
            int articleId,
            int companyId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
