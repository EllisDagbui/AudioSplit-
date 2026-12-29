using System.Threading.Channels;

namespace AudioSplit.Services;

/// <summary>
/// Serialized single-consumer background work queue so blocking Core Audio / WASAPI
/// operations (enumeration, route start/stop, endpoint switching, volume sync) execute
/// strictly off the WPF UI thread in deterministic FIFO order.
/// </summary>
public sealed class BackgroundWorkQueue : IDisposable
{
    private readonly Channel<Func<Task>> _channel;
    private readonly Task _consumer;
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public BackgroundWorkQueue()
    {
        _channel = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _consumer = Task.Run(ProcessAsync);
    }

    public void Enqueue(Action work)
    {
        if (_disposed || work is null) return;
        _channel.Writer.TryWrite(() =>
        {
            work();
            return Task.CompletedTask;
        });
    }

    public void Enqueue(Func<Task> work)
    {
        if (_disposed || work is null) return;
        _channel.Writer.TryWrite(work);
    }

    private async Task ProcessAsync()
    {
        try
        {
            await foreach (Func<Task> item in _channel.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                try
                {
                    await item().ConfigureAwait(false);
                }
                catch
                {
                    // Individual work items handle and surface their own errors.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _channel.Writer.TryComplete();
        _cts.Cancel();
        try { _consumer.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        _cts.Dispose();
    }
}
