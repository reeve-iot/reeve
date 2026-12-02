using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAbstractions.Repairs;

namespace PluginForPool;

public sealed class PoolFixturePlugin : IInputPlugin, INotificationSink
{
    private const string SourceId = "fixture-1";
    private const string NotificationsSourceId = "notifications";
    private const int HugeStateLength = 2 * 1024 * 1024;
    private const int StoredPatternLength = 1024 * 1024;

    private static readonly ManualResetEventSlim NeverSet = new(false);
    private static int _loadedInstances;

    private readonly IReadOnlyDictionary<string, string> _config;
    private readonly IPluginHostServices _host;
    private readonly int _instanceNumber;
    private PluginHealthStatus _status = PluginHealthStatus.Healthy;
    private string _healthMode;
    private Stream? _openStream;

    public PoolFixturePlugin(IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        _config = config;
        _host = host;
        _instanceNumber = Interlocked.Increment(ref _loadedInstances);
        Probe("creating");
        if (Setting("create", "").StartsWith("wait:", StringComparison.Ordinal))
        {
            WaitForFile(Setting("create", "")["wait:".Length..]);
        }

        if (Setting("ctor-event", "") == "1")
        {
            host.DeviceEvents.DeviceStateChangedAsync("ctor-1", "{\"n\":1}", CancellationToken.None).GetAwaiter().GetResult();
        }

        _healthMode = Setting("health", "");
        if (config.TryGetValue("health", out var health) && Enum.TryParse<PluginHealthStatus>(health, true, out var parsed))
        {
            _status = parsed;
        }
    }

    public bool SupportsTypedCommands => true;

    public bool SupportsRedescribe => true;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Probe("starting");
        if (Setting("thread", "") == "foreground")
        {
            new Thread(() => NeverSet.Wait()) { IsBackground = false }.Start();
        }

        if (Setting("start", "").StartsWith("block:", StringComparison.Ordinal))
        {
            WaitForFile(Setting("start", "")["block:".Length..]);
        }

        if (Setting("start", "").StartsWith("blockthrow:", StringComparison.Ordinal))
        {
            WaitForFile(Setting("start", "")["blockthrow:".Length..]);
            throw new InvalidOperationException("start refused after blocking");
        }

        switch (Setting("start", "ok"))
        {
            case "throw":
                throw new InvalidOperationException("start refused");
            case "logthrow":
                _host.Logger.LogInformation("fixture start failing");
                throw new InvalidOperationException("start refused");
            case "wait":
                await Task.Delay(Timeout.Infinite, cancellationToken);
                break;
            case "hang":
                await new TaskCompletionSource().Task;
                break;
        }

        foreach (var step in Setting("emit", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            await Emit(step, cancellationToken);
        }

        Probe($"started {Environment.ProcessId}");
        if (Setting("echo", "") is { Length: > 0 } field && _config.TryGetValue(field, out var echoed))
        {
            Probe(echoed);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Probe("stopping");
        if (Setting("stop", "ok") == "hang")
        {
            await new TaskCompletionSource().Task;
        }

        if (Setting("stop", "").StartsWith("block:", StringComparison.Ordinal))
        {
            WaitForFile(Setting("stop", "")["block:".Length..]);
        }

        Probe("stopped");
    }

    public PluginHealthReport GetHealth()
    {
        Probe("health");
        switch (_healthMode)
        {
            case "throw":
                throw new InvalidOperationException("health refused");
            case "timeout":
                throw new TimeoutException("health getter timed out itself");
            case "hang":
                NeverSet.Wait();
                break;
        }

        return new PluginHealthReport(_status, null, DateTimeOffset.UtcNow);
    }

    public Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        Probe("resync");
        return Task.CompletedTask;
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        switch (commandName)
        {
            case "set-health":
                _status = Enum.Parse<PluginHealthStatus>(payloadJson.Trim('"'), true);
                break;
            case "set-health-mode":
                _healthMode = payloadJson.Trim('"');
                break;
            case "hang":
                await Task.Delay(Timeout.Infinite, cancellationToken);
                break;
            case var blocking when blocking.StartsWith("block:", StringComparison.Ordinal):
                Probe("blocking");
                WaitForFile(blocking["block:".Length..]);
                break;
            case "echo":
                await _host.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, payloadJson, cancellationToken);
                break;
            case "store":
                await StoreAsync(cancellationToken);
                break;
            case "open":
                await OpenAsync(cancellationToken);
                break;
            default:
                throw new NotSupportedException($"The fixture has no command {commandName}.");
        }
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        if (Setting("typed", "ok") == "unsupported")
        {
            throw new NotSupportedException("typed commands are refused");
        }

        var isOn = command.Values.FirstOrDefault()?.BoolValue ?? false;
        await _host.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, SwitchState(deviceSourceId, isOn), null, cancellationToken);
    }

    public ValueTask<RedescribeResult> RedescribeDeviceAsync(string sourceId, RedescribeOptions options, CancellationToken ct) =>
        Setting("redescribe", "") == "described"
            ? ValueTask.FromResult<RedescribeResult>(new RedescribeResult.Described([new DiscoveredUnknownDevice(sourceId, "Redescribed device", null)]))
            : ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotSupported("the fixture describes nothing"));

    public async Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        if (title == "fail")
        {
            throw new InvalidOperationException("notification refused");
        }

        var json = JsonSerializer.Serialize(new Dictionary<string, string> { ["title"] = title, ["message"] = message });
        await _host.DeviceEvents.DeviceStateChangedAsync(NotificationsSourceId, json, cancellationToken);
    }

    public Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyCollection<NotificationChannelResult>>([new NotificationChannelResult("fixture", true, null)]);

    public async ValueTask DisposeAsync()
    {
        if (Setting("dispose", "").StartsWith("wait:", StringComparison.Ordinal))
        {
            var path = Setting("dispose", "")["wait:".Length..];
            Probe("disposing");
            await Task.Run(() => WaitForFile(path));
        }

        if (Setting("dispose", "").StartsWith("waitthrow:", StringComparison.Ordinal))
        {
            var path = Setting("dispose", "")["waitthrow:".Length..];
            Probe("disposing");
            await Task.Run(() => WaitForFile(path));
            Probe("dispose-failing");
            throw new InvalidOperationException("dispose refused after waiting");
        }

        switch (Setting("dispose", ""))
        {
            case "throw":
                throw new InvalidOperationException("dispose refused");
            case "unsupported":
                throw new NotSupportedException("dispose refused");
        }

        switch (Setting("dispose-emit", ""))
        {
            case "log":
                _host.Logger.LogInformation("fixture dispose line");
                break;
            case "event":
                await _host.DeviceEvents.DeviceStateChangedAsync("dispose-1", "{\"n\":1}", CancellationToken.None);
                break;
        }

        Probe("disposed");
    }

    private async Task StoreAsync(CancellationToken cancellationToken)
    {
        var storage = _host.TryGet<IObjectStorageAccess>()?.Storage;
        if (storage is null)
        {
            Probe("no-storage");
            return;
        }

        var key = Setting("storage", "");
        var pattern = new byte[StoredPatternLength];
        for (var index = 0; index < pattern.Length; index++)
        {
            pattern[index] = (byte)((index * 31) + 7);
        }

        await storage.PutStreamAsync(key, new MemoryStream(pattern), pattern.Length, null, cancellationToken);
        await using var stored = await storage.OpenReadAsync(key, cancellationToken)
            ?? throw new InvalidOperationException("The stored object cannot be read back.");
        Probe(Convert.ToHexString(await SHA256.HashDataAsync(stored, cancellationToken)));
    }

    private async Task OpenAsync(CancellationToken cancellationToken)
    {
        var storage = _host.TryGet<IObjectStorageAccess>()?.Storage;
        if (storage is null)
        {
            Probe("no-storage");
            return;
        }

        _openStream = await storage.OpenReadAsync(Setting("storage", ""), cancellationToken)
            ?? throw new InvalidOperationException("The object to open does not exist.");
        var first = new byte[1];
        if (await _openStream.ReadAsync(first, cancellationToken) != 1)
        {
            throw new InvalidOperationException("The opened object is empty.");
        }

        Probe("opened");
    }

    private static void WaitForFile(string path)
    {
        using var signal = new ManualResetEventSlim(false);
        using var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!);
        watcher.Created += (_, _) => signal.Set();
        watcher.Changed += (_, _) => signal.Set();
        watcher.EnableRaisingEvents = true;
        while (!File.Exists(path))
        {
            signal.Wait();
            signal.Reset();
        }
    }

    private async Task Emit(string step, CancellationToken cancellationToken)
    {
        var events = _host.DeviceEvents;
        if (step.StartsWith("burst:", StringComparison.Ordinal))
        {
            var count = int.Parse(step["burst:".Length..]);
            var sends = Enumerable.Range(0, count)
                .Select(index => events.DeviceStateChangedAsync(SourceId, $"{{\"n\":{index + 1}}}", cancellationToken))
                .ToList();
            await Task.WhenAll(sends);
            _host.Logger.LogInformation("burst ok");
            return;
        }

        switch (step)
        {
            case "discover":
                await events.DeviceDiscoveredAsync(new DiscoveredUnknownDevice(SourceId, "Fixture device", null), cancellationToken);
                break;
            case "state":
                await events.DeviceStateChangedAsync(SourceId, SwitchState(SourceId, true), null, cancellationToken);
                break;
            case "raw-state":
                await events.DeviceStateChangedAsync(SourceId, "{\"on\":true}", cancellationToken);
                break;
            case "capabilities":
                var power = new CapabilityAvailability("power", CapabilityKind.Toggle, true, "Power");
                await events.DeviceCapabilitiesChangedAsync(SourceId, new CapabilityAvailabilityDescriptor(DeviceType.Switch, [power]), cancellationToken);
                break;
            case "availability":
                await events.DeviceAvailabilityChangedAsync(SourceId, true, cancellationToken);
                break;
            case "event":
                var occurred = new DeviceEventOccurredEvent(Guid.Empty, "button", new DeviceEventPayload(ButtonIndex: 1), DateTimeOffset.UnixEpoch);
                await events.DeviceEventOccurredAsync(SourceId, occurred, null, null, cancellationToken);
                break;
            case "remove":
                await events.DeviceRemovedAsync(SourceId, cancellationToken);
                break;
            case "log":
                _host.Logger.LogInformation("fixture log line");
                _host.Logger.LogInformation("fixture instance {Number}", _instanceNumber);
                break;
            case "audit":
                await _host.AuditSink.WriteAsync("fixture.audit", "fixture", null, null, null, cancellationToken);
                break;
            case "issue":
                await _host.IssueRegistry.RaiseIssueAsync("fixture-issue", IssueSeverity.Warning, "fixture issue", cancellationToken: cancellationToken);
                break;
            case "clear-issue":
                await _host.IssueRegistry.ClearIssueAsync("fixture-issue", cancellationToken);
                break;
            case "audit-object":
                await _host.AuditSink.WriteAsync("fixture.audit", "fixture", null, null, new { reason = "x", count = 2 }, cancellationToken);
                break;
            case "issue-report":
                await _host.IssueRegistry.RaiseIssueAsync(
                    new IssueReport { Code = "fixture-issue", Severity = IssueSeverity.Error, Message = "fixture issue", Subject = "device-1", DocsUrl = "https://example.org/docs" },
                    cancellationToken);
                break;
            case "clear-issue-subject":
                await _host.IssueRegistry.ClearIssueAsync("fixture-issue", "device-1", cancellationToken);
                break;
            case "scopes":
                _host.Logger.LogInformation(
                    "scopes Switch={Switch} Light={Light}",
                    _host.GrantedDeviceTypes.Admits("Switch"),
                    _host.GrantedDeviceTypes.Admits("Light"));
                break;
            case "protect":
                var plain = new byte[] { 1, 2, 3 };
                var restored = _host.DataProtector.Unprotect(_host.DataProtector.Protect(plain));
                _host.Logger.LogInformation(restored.AsSpan().SequenceEqual(plain) ? "protect round trip ok" : "protect round trip mismatch");
                break;
            case "huge-state":
                try
                {
                    await events.DeviceStateChangedAsync(SourceId, "{\"v\":\"" + new string('x', HugeStateLength) + "\"}", cancellationToken);
                }
                catch (Exception exception)
                {
                    _host.Logger.LogInformation("huge-state failed with {ExceptionType}", exception.GetType().Name);
                }

                break;
            default:
                throw new InvalidOperationException($"The fixture has no emit step {step}.");
        }
    }

    private static SwitchDevice SwitchState(string sourceId, bool isOn) =>
        new(Guid.Empty, sourceId, "Fixture device", true, null, [new SwitchChannel(0, isOn)]);

    private string Setting(string key, string fallback) => _config.TryGetValue(key, out var value) ? value : fallback;

    private void Probe(string line)
    {
        if (_config.TryGetValue("probe", out var path) && path.Length > 0)
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }
    }
}
