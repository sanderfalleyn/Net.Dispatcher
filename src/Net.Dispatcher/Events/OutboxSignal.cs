using System.Threading.Channels;

namespace Net.Dispatcher.Events;

/// <summary>Wakes the delivery of the outbox when a commit in this app stored events, so they need not wait for the polling interval.</summary>
internal sealed class OutboxSignal
{
    private readonly Channel<bool> signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Notify() => signals.Writer.TryWrite(true);

    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await signals.Reader.WaitToReadAsync(timeoutSource.Token);
            signals.Reader.TryRead(out _);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The polling interval passed without a signal.
        }
    }
}
