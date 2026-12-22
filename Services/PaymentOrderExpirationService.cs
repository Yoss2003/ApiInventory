using Microsoft.Extensions.DependencyInjection;

namespace InventoryAPI.Services;

/// <summary>
/// Ejecuta periódicamente el barrido de órdenes vencidas. Cada ciclo usa un scope nuevo
/// para no retener servicios scoped ni un DbContext durante toda la vida del worker.
/// </summary>
public sealed class PaymentOrderExpirationService(
    IServiceScopeFactory scopeFactory,
    ILogger<PaymentOrderExpirationService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ErrorRetryInterval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var nextDelay = PollInterval;

            try
            {
                using var scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider
                    .GetRequiredService<PaymentOrderExpirationProcessor>();

                var batch = await processor.ProcessBatchAsync(stoppingToken);

                if (batch.ReleasedCount > 0)
                {
                    logger.LogInformation(
                        "Se liberaron {ReleasedCount} órdenes de pago vencidas.",
                        batch.ReleasedCount);
                }

                if (batch.DeferredCount > 0)
                {
                    logger.LogDebug(
                        "Se difirió la expiración de {DeferredCount} órdenes por una transición concurrente o un estado no cerrable.",
                        batch.DeferredCount);
                }

                if (batch.FailedCount > 0)
                {
                    logger.LogWarning(
                        "No se pudo completar la expiración de {FailedCount} órdenes del lote.",
                        batch.FailedCount);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Error durante la expiración automática de órdenes de pago.");
                nextDelay = ErrorRetryInterval;
            }

            try
            {
                await Task.Delay(nextDelay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
