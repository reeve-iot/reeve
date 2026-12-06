using System.Threading.Channels;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed record WasmEventPumpOptions
{
    public int Capacity { get; init; } = 256;

    public TimeSpan PerEventTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan DisposeTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public string ExportName { get; init; } = "on_event";
}

public sealed class WasmEventPump : IAsyncDisposable
{
    private readonly IWasmRuntime _runtime;
    private readonly IWasmModule _module;
    private readonly WasmEventPumpOptions _options;
    private readonly Func<string, CancellationToken, Task>? _onResult;
    private readonly Action<string, Exception>? _onError;
    private readonly Channel<string> _channel;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _consumer;
    private long _dropped;
    private int _disposeGuard;

    public WasmEventPump(
        IWasmRuntime runtime,
        IWasmModule module,
        WasmEventPumpOptions options,
        Func<string, CancellationToken, Task>? onResult = null,
        Action<string, Exception>? onError = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _module = module ?? throw new ArgumentNullException(nameof(module));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _onResult = onResult;
        _onError = onError;
        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(Math.Max(1, options.Capacity))
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _consumer = Task.Run(ConsumeAsync, CancellationToken.None);
    }

    public long DroppedCount => Interlocked.Read(ref _dropped);

    public bool Enqueue(string eventJson)
    {
        if (_channel.Writer.TryWrite(eventJson))
        {
            return true;
        }

        Interlocked.Increment(ref _dropped);
        return false;
    }

    private async Task ConsumeAsync()
    {
        var ct = _shutdown.Token;
        try
        {
            await foreach (var ev in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_options.PerEventTimeout);
                try
                {
                    string response;
                    try
                    {
                        response = await _runtime
                            .CallAsync(_module, _options.ExportName, ev, timeout.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        throw new WasmInvocationException(
                            $"WASM export '{_options.ExportName}' exceeded its per-event timeout of {_options.PerEventTimeout}.", ex)
                        {
                            ExportName = _options.ExportName,
                        };
                    }
                    if (_onResult is not null)
                    {
                        await _onResult(response, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    try { _onError?.Invoke(ev, ex); } catch { }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeGuard, 1) == 1)
        {
            return;
        }

        _channel.Writer.TryComplete();
        await _shutdown.CancelAsync().ConfigureAwait(false);
        try
        {
            await _consumer.WaitAsync(_options.DisposeTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            var abandoned = new WasmInvocationException(
                $"WASM export '{_options.ExportName}' was still running {_options.DisposeTimeout} after the pump stopped; its event was abandoned.",
                ex)
            {
                ExportName = _options.ExportName,
            };
            try { _onError?.Invoke("<stop>", abandoned); } catch { }
            return;
        }
        catch
        {
        }

        _shutdown.Dispose();
    }
}
