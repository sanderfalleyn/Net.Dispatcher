using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Net.Dispatcher.Events;

/// <summary>
/// Delivers the outbox in the background while the app runs; registered by WithEvents. It checks the outbox every
/// polling interval, and right away when a commit in this app stored events.
/// </summary>
internal sealed class OutboxDeliveryService(
    OutboxDelivery delivery,
    OutboxSignal signal,
    EventOptions options,
    IServiceScopeFactory scopes,
    ILogger<OutboxDeliveryService> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Without an outbox no event could ever be stored: the app refuses to start.
        await using (var scope = scopes.CreateAsyncScope())
        {
            if (scope.ServiceProvider.GetRequiredService<IOutbox>() is NoOutbox) throw new InvalidOperationException(NoOutbox.Problem);
        }

        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                // A full batch means that more rows may be due.
                if (await DeliverAsync(stoppingToken) >= options.BatchSize) continue;

                await signal.WaitAsync(options.PollingInterval, stoppingToken);
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // The app stops. A database may report a cancelled command with an exception of its own.
        }
    }

    private async Task<int> DeliverAsync(CancellationToken stoppingToken)
    {
        try
        {
            return await delivery.DeliverDueAsync(stoppingToken);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            EventLog.OutboxFailed(logger, exception);
            return 0;
        }
    }
}
