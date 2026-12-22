using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin : IInputPlugin, INotificationSink
{
    private const string ThrowSetting = "throw";
    private const string WaitPrefix = "wait:";
    private const string BlockPrefix = "block:";
    private const string StartSetting = "start";
    private const string DisposeSetting = "dispose";
    private const string FixtureIssueCode = "fixture-issue";
    private const string SourceId = "fixture-1";
    private const string NotificationsSourceId = "notifications";
    private const int HugeStateLength = 2 * 1024 * 1024;

    private static readonly ManualResetEventSlim NeverSet = new(false);
    private static int _loadedInstances;

    private readonly IReadOnlyDictionary<string, string> _config;
    private readonly IPluginHostServices _host;
    private readonly int _instanceNumber;
    private readonly FixtureBackground _background = new();
    private PluginHealthStatus _status = PluginHealthStatus.Healthy;
    private string _healthMode;

    public PoolFixturePlugin(IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        _config = config;
        _host = host;
        _instanceNumber = Interlocked.Increment(ref _loadedInstances);
        StartMeter();
        Probe("creating");
        if (Setting("create", "").StartsWith(WaitPrefix, StringComparison.Ordinal))
        {
            WaitForFile(Setting("create", "")[WaitPrefix.Length..]);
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

    public bool SupportsTypedCommands
    {
        get
        {
            var capability = Setting("capability", "");
            if (capability.StartsWith(WaitPrefix, StringComparison.Ordinal))
            {
                Probe("capability");
                WaitForFile(capability[WaitPrefix.Length..]);
            }

            return capability == "throw" ? throw new InvalidOperationException("capability refused") : true;
        }
    }

    public bool SupportsRedescribe => true;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Probe("starting");
        if (Setting("thread", "") == "foreground")
        {
            new Thread(() => NeverSet.Wait(FixtureGates.Bound, CancellationToken.None)) { IsBackground = false }.Start();
        }

        if (Setting(StartSetting, "").StartsWith(BlockPrefix, StringComparison.Ordinal))
        {
            WaitForFile(Setting(StartSetting, "")[BlockPrefix.Length..]);
        }

        if (Setting(StartSetting, "").StartsWith("blockthrow:", StringComparison.Ordinal))
        {
            WaitForFile(Setting(StartSetting, "")["blockthrow:".Length..]);
            throw new InvalidOperationException("start refused after blocking");
        }

        switch (Setting(StartSetting, "ok"))
        {
            case ThrowSetting:
                throw new InvalidOperationException("start refused");
            case "logthrow":
                _host.Logger.LogInformation("fixture start failing");
                throw new InvalidOperationException("start refused");
            case "wait":
                await Task.Delay(Timeout.Infinite, cancellationToken);
                break;
            case "hang":
                if (Setting("start-gate", "") is not { Length: > 0 } startGate)
                {
                    throw new InvalidOperationException("start=hang needs a start-gate file the rig can release.");
                }

                WaitForFile(startGate);
                break;
        }

        foreach (var step in Setting("emit", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            await Emit(step, cancellationToken);
        }

        await FixtureFacadeActions.RunAsync(_config, _host, Probe, cancellationToken, _background);
        FeedProbe.Subscribe(_config, _host, Probe);
        StartLeakedCalls();
        await HoldLeaseAsync();

        Probe($"started-by {_host.ReplicaId}");
        Probe($"started {Environment.ProcessId}");
        if (Setting("echo", "") is { Length: > 0 } field && _config.TryGetValue(field, out var echoed))
        {
            Probe(echoed);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _background.StopAsync();
        Probe("stopping");
        await ReleaseOwnedAsync();
        if (Setting("stop", "ok") == "hang")
        {
            await new TaskCompletionSource().Task;
        }

        if (Setting("stop", "").StartsWith(BlockPrefix, StringComparison.Ordinal))
        {
            WaitForFile(Setting("stop", "")[BlockPrefix.Length..]);
        }

        Probe("stopped");
    }

    public PluginHealthReport GetHealth()
    {
        Probe("health");
        switch (_healthMode)
        {
            case ThrowSetting:
                throw new InvalidOperationException("health refused");
            case "timeout":
                throw new TimeoutException("health getter timed out itself");
            case "hang":
                FixtureGates.Hold(NeverSet);
                break;
        }

        return new PluginHealthReport(_status, null, DateTimeOffset.UtcNow);
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        Probe("resync");
        await HolderCallAsync((ownership, resource) => ownership.TriggerResyncOnHolderAsync(resource, cancellationToken));
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        CountCommand(commandName);
        await HolderCallAsync((ownership, resource) => ownership.SendDeviceCommandToHolderAsync(resource, deviceSourceId, commandName, payloadJson, cancellationToken));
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
            case var blocking when blocking.StartsWith(BlockPrefix, StringComparison.Ordinal):
                Probe("blocking");
                WaitForFile(blocking[BlockPrefix.Length..]);
                break;
            case "echo":
                await _host.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, payloadJson, cancellationToken);
                break;
            case "fetch":
                await Fetch(cancellationToken);
                break;
            case "block-statics":
                await _host.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, JsonSerializer.Serialize(PoolCountingBlockFactory.Statics), cancellationToken);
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

        await HolderCallAsync((ownership, resource) => ownership.SendDeviceCommandToHolderAsync(resource, deviceSourceId, command, cancellationToken));
        var isOn = command.Values is [{ } firstValue, ..] && (firstValue.BoolValue ?? false);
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
        StopMeter();
        await _background.StopAsync();
        if (Setting(DisposeSetting, "").StartsWith(WaitPrefix, StringComparison.Ordinal))
        {
            var path = Setting(DisposeSetting, "")[WaitPrefix.Length..];
            Probe("disposing");
            await Task.Run(() => WaitForFile(path), CancellationToken.None);
        }

        if (Setting(DisposeSetting, "").StartsWith("waitthrow:", StringComparison.Ordinal))
        {
            var path = Setting(DisposeSetting, "")["waitthrow:".Length..];
            Probe("disposing");
            await Task.Run(() => WaitForFile(path), CancellationToken.None);
            Probe("dispose-failing");
            throw new InvalidOperationException("dispose refused after waiting");
        }

        switch (Setting(DisposeSetting, ""))
        {
            case ThrowSetting:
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

    private static void WaitForFile(string path) => FixtureGates.WaitForFile(path, FixtureGates.Bound);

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
                if (_host.Logger.IsEnabled(LogLevel.Information))
                {
                    _host.Logger.LogInformation("fixture instance {Number}", _instanceNumber);
                }

                break;
            case "audit":
                await _host.AuditSink.WriteAsync("fixture.audit", "fixture", null, null, null, cancellationToken);
                break;
            case "issue":
                await _host.IssueRegistry.RaiseIssueAsync(FixtureIssueCode, IssueSeverity.Warning, "fixture issue", cancellationToken: cancellationToken);
                break;
            case "clear-issue":
                await _host.IssueRegistry.ClearIssueAsync(FixtureIssueCode, cancellationToken);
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
                await _host.IssueRegistry.ClearIssueAsync(FixtureIssueCode, "device-1", cancellationToken);
                break;
            case "scopes":
                if (_host.Logger.IsEnabled(LogLevel.Information))
                {
                    _host.Logger.LogInformation(
                        "scopes Switch={Switch} Light={Light}",
                        _host.GrantedDeviceTypes.Admits("Switch"),
                        _host.GrantedDeviceTypes.Admits("Light"));
                }

                break;
            case "protect":
                var plain = new byte[] { 1, 2, 3 };
                var restored = _host.DataProtector.Unprotect(_host.DataProtector.Protect(plain));
                if (restored.AsSpan().SequenceEqual(plain))
                {
                    _host.Logger.LogInformation("protect round trip ok");
                }
                else
                {
                    _host.Logger.LogInformation("protect round trip mismatch");
                }

                break;
            case "huge-state":
                try
                {
                    await events.DeviceStateChangedAsync(SourceId, "{\"v\":\"" + new string('x', HugeStateLength) + "\"}", cancellationToken);
                }
                catch (Exception exception)
                {
                    if (_host.Logger.IsEnabled(LogLevel.Information))
                    {
                        _host.Logger.LogInformation("huge-state failed with {ExceptionType}", exception.GetType().Name);
                    }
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
            FixtureProbe.Write(path, line);
        }
    }
}
