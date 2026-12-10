using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;

namespace Reeve.ObsE2eAdapter;

internal static class Program
{
    private const string Usage = """
        obs-e2e-adapter — a gateway-dialing test fixture driven by stdin.

        Environment: REEVE_GATEWAY_URL, REEVE_WORKLOAD_TOKEN, REEVE_INSTANCE_ID, REEVE_SPEC_HASH, REEVE_APP_VERSION.

        Commands, one per line:
          connect [url]           connect (or reconnect) to url, defaulting to REEVE_GATEWAY_URL
          disconnect              end the current session and stay offline
          discover <id>           emit one discovered-device frame
          state <id> <value>      emit one state frame and keep it in the snapshot
          emit <id> <count>       emit count state frames, values 1..count
          commands                print every command received so far
          quit                    disconnect and exit

        A publishing command answers "ok <command> enqueued <n>", or "error <command> enqueued <n> of <m>"
        when the bounded publish channel dropped one; publishing is never reported ok on a short count.
        """;

    private static async Task<int> Main(string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h"))
        {
            Console.WriteLine(Usage);
            return 0;
        }

        WorkloadSessionOptions options;
        try
        {
            options = WorkloadSessionEnvironment.FromEnvironment();
        }
        catch (InvalidOperationException exception)
        {
            await Console.Error.WriteLineAsync(exception.Message);
            return 2;
        }

        var adapter = new FixtureAdapter(options);
        await adapter.ConnectAsync(options.GatewayUrl);

        string? line;
        while ((line = Console.ReadLine()) is not null)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0) continue;
            if (string.Equals(parts[0], "quit", StringComparison.Ordinal)) break;
            await adapter.RunCommandAsync(parts);
        }

        await adapter.DisconnectAsync();
        Console.WriteLine("bye");
        return 0;
    }
}

internal sealed class FixtureAdapter(WorkloadSessionOptions template) : IWorkloadSessionOwner, IWorkloadSessionObserver
{
    private readonly ConcurrentDictionary<string, long> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _commands = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);

    private WorkloadSessionClient? _client;
    private CancellationTokenSource? _cts;
    private Task? _run;
    private volatile bool _established;

    public async Task RunCommandAsync(string[] parts)
    {
        switch (parts[0])
        {
            case "connect":
                var url = parts.Length > 1 ? new Uri(parts[1], UriKind.Absolute) : template.GatewayUrl;
                await ConnectAsync(url);
                break;

            case "disconnect":
                await DisconnectAsync();
                Console.WriteLine("ok disconnect");
                break;

            case "discover" when parts.Length >= 2:
                Report(_client?.PublishAsync(DiscoveredOf(parts[1]), CancellationToken.None) == true, $"discover {parts[1]}", 1, 1);
                break;

            case "state" when parts.Length >= 3 && long.TryParse(parts[2], CultureInfo.InvariantCulture, out var value):
                Report(Publish(parts[1], value), $"state {parts[1]} {value}", 1, 1);
                break;

            case "emit" when parts.Length >= 3 && int.TryParse(parts[2], CultureInfo.InvariantCulture, out var count):
                var enqueued = 0;
                for (var i = 1; i <= count; i++)
                    if (Publish(parts[1], i))
                        enqueued++;
                Report(enqueued == count, $"emit {parts[1]} {count}", enqueued, count);
                break;

            case "commands":
                foreach (var command in _commands) Console.WriteLine($"command {command}");
                Console.WriteLine($"ok commands {_commands.Count}");
                break;

            default:
                Console.WriteLine($"error unknown-command {string.Join(' ', parts)}");
                break;
        }
    }

    public async Task ConnectAsync(Uri gatewayUrl)
    {
        await DisconnectAsync();
        await _sessionGate.WaitAsync(CancellationToken.None);
        try
        {
            var options = Rebind(gatewayUrl);
            _established = false;
            _cts = new CancellationTokenSource();
            _client = new WorkloadSessionClient(
                options, new ClientWebSocketTransportFactory(gatewayUrl, options.WorkloadToken), this, this);
            _run = _client.RunAsync(_cts.Token);
        }
        finally
        {
            _sessionGate.Release();
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!_established && DateTime.UtcNow < deadline) await Task.Delay(100, CancellationToken.None);
        Console.WriteLine(_established ? $"ok connect {gatewayUrl}" : $"error connect-timeout {gatewayUrl}");
    }

    public async Task DisconnectAsync()
    {
        await _sessionGate.WaitAsync(CancellationToken.None);
        try
        {
            if (_cts is null) return;
            await _cts.CancelAsync();
            if (_run is not null)
            {
                try { await _run; } catch (OperationCanceledException) { }
            }

            if (_client is not null) await _client.DisposeAsync();
            _cts.Dispose();
            _cts = null;
            _run = null;
            _client = null;
            _established = false;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private WorkloadSessionOptions Rebind(Uri gatewayUrl) => new()
    {
        GatewayUrl = gatewayUrl,
        WorkloadToken = template.WorkloadToken,
        InstanceId = template.InstanceId,
        AppVersion = template.AppVersion,
        SpecHash = template.SpecHash,
        BackoffBaseDelay = TimeSpan.FromMilliseconds(250),
        BackoffMaxDelay = TimeSpan.FromSeconds(5),
    };

    private static void Report(bool complete, string what, int enqueued, int wanted) =>
        Console.WriteLine(complete
            ? $"ok {what} enqueued {enqueued}"
            : $"error {what} enqueued {enqueued} of {wanted}");

    private bool Publish(string externalId, long value)
    {
        _states[externalId] = value;
        return _client?.PublishAsync(StateOf(externalId, value), CancellationToken.None) == true;
    }

    private static DeviceStateMessage StateOf(string externalId, long value) =>
        new(externalId, new Dictionary<string, object> { ["value"] = value });

    private static DiscoveredDeviceMessage DiscoveredOf(string externalId) =>
        new(externalId, "obs-e2e", FriendlyName: externalId);

    public ValueTask<SnapshotPayload> BuildSnapshotAsync(CancellationToken cancellationToken)
    {
        var devices = _states.Keys.Order(StringComparer.Ordinal).Select(DiscoveredOf).ToList();
        var states = _states.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => StateOf(pair.Key, pair.Value))
            .ToList();
        return ValueTask.FromResult(new SnapshotPayload(devices, states));
    }

    public ValueTask<AdapterCommandResponse> HandleCommandAsync(AdapterCommand command, CancellationToken cancellationToken)
    {
        var record = JsonSerializer.Serialize(new { command.CommandKind, command.CorrelationId, command.PayloadJson });
        _commands.Enqueue(record);
        Console.WriteLine($"command {record}");
        return ValueTask.FromResult(new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: command.PayloadJson));
    }

    public void OnSessionEstablished()
    {
        _established = true;
        Console.WriteLine("session established");
    }

    public void OnSessionFaulted(Exception exception) => Console.WriteLine($"session faulted {exception.GetType().Name}");

    public void OnConnectFailed(Exception exception) => Console.WriteLine($"session connect-failed {exception.Message}");

    public void OnServerClose(string? reason) => Console.WriteLine($"session closed {reason}");
}
