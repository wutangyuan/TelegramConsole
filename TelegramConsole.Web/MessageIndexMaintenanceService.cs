using TelegramConsole.Core;
using TelegramConsole.Infrastructure;

internal sealed class MessageIndexMaintenanceService(
    MessageIndexStore store,
    ISettingsStore settingsStore,
    ILogger<MessageIndexMaintenanceService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Give account startup and the first message indexing a chance to finish.
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var settings = settingsStore.Load().MessageIndexRetention;
                if (settings.Enabled)
                {
                    var result = await store.CleanupAsync(
                        settings.RetentionDays,
                        settings.MaxRowsPerAccount,
                        settings.BatchSize,
                        stoppingToken);
                    if (result.TotalDeleted > 0)
                        logger.LogInformation(
                            "Message index cleanup removed {Deleted} rows; {Remaining} rows remain.",
                            result.TotalDeleted, result.RemainingRows);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Message index cleanup failed; it will be retried next interval.");
            }

            var intervalHours = Math.Clamp(settingsStore.Load().MessageIndexRetention.CleanupIntervalHours, 1, 168);
            await Task.Delay(TimeSpan.FromHours(intervalHours), stoppingToken);
        }
    }
}
