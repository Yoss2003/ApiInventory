using InventoryAPI.Data;
using InventoryAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

/// <summary>
/// Deletes temporary import staging data after its expiry window.
/// Committed batches are retained for the later idempotency/audit workflow.
/// </summary>
public sealed class ImportBatchCleanupService(
    IServiceProvider serviceProvider,
    ILogger<ImportBatchCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = serviceProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = DateTime.UtcNow;

                var expiredBatches = await db.ImportBatches
                    .Where(batch =>
                        batch.Status != ImportBatchStatuses.Committed &&
                        batch.ExpiresAtUtc <= now)
                    .OrderBy(batch => batch.ExpiresAtUtc)
                    .Take(500)
                    .ToListAsync(stoppingToken);

                if (expiredBatches.Count > 0)
                {
                    db.ImportBatches.RemoveRange(expiredBatches);
                    await db.SaveChangesAsync(stoppingToken);
                    logger.LogInformation(
                        "Se eliminaron {Count} lotes temporales de importación vencidos.",
                        expiredBatches.Count);
                }

                await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Error durante la limpieza de lotes temporales de importación.");
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }
}
