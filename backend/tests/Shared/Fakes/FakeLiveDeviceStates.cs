using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Tests.Shared;

internal sealed class FakeLiveDeviceStates(IServiceScopeFactory? stored = null) : ILiveDeviceStates
{
    private readonly Dictionary<Guid, HeldSourceState[]> held = [];
    private readonly Dictionary<Guid, AcceptedDeviceCommand[]> commands = [];
    private readonly Dictionary<(Guid SourceId, Guid LogicalDeviceId), DeviceStateRow> unwritten = [];
    private readonly Dictionary<(Guid LogicalDeviceId, Guid SourceId), HeldSourceState> reported = [];
    private readonly Lock gate = new();
    private readonly List<(Guid LogicalDeviceId, DeviceReport[] Reports)> reportCalls = [];

    public List<AskedDevice[]> Reads { get; } = [];

    public List<(Guid LogicalDeviceId, AcceptedDeviceCommand Command)> Accepted { get; } = [];

    public List<Guid[]> Resets { get; } = [];

    public List<(Guid LogicalDeviceId, FinishedDeviceCommand Command)> Finished { get; } = [];

    public List<(Guid LogicalDeviceId, WaitingRun Run)> Attached { get; } = [];

    public List<(Guid LogicalDeviceId, Guid ExecutionId, long WaitSequence)> Detached { get; } = [];

    public (Guid LogicalDeviceId, DeviceReport[] Reports)[] ReportCalls
    {
        get
        {
            lock (gate)
            {
                return [.. reportCalls];
            }
        }
    }

    public HashSet<(Guid LogicalDeviceId, Guid SourceId)> NotMine { get; } = [];

    public Func<Guid, Task>? Answering { get; set; }

    public Exception? Failure { get; set; }

    public bool HoldsStoredCommands { get; init; }

    public Func<Task>? Finishing { get; set; }

    public Action? Accepting { get; set; }

    public void Hold(Guid logicalDeviceId, params HeldSourceState[] states)
    {
        lock (gate)
        {
            held[logicalDeviceId] = states;
            foreach (var key in reported.Keys.Where(key => key.LogicalDeviceId == logicalDeviceId).ToArray())
            {
                reported.Remove(key);
            }
        }
    }

    public void Command(Guid logicalDeviceId, params AcceptedDeviceCommand[] accepted) =>
        commands[logicalDeviceId] = accepted;

    public void LeaveUnwritten(DeviceStateRow row) => unwritten[(row.SourceId, row.LogicalDeviceId)] = row;

    public async Task<IReadOnlyDictionary<Guid, DeviceReading>> ReadAsync(
        IReadOnlyCollection<AskedDevice> devices, CancellationToken cancellationToken)
    {
        ThrowIfTold();
        Reads.Add([.. devices]);
        var readings = new Dictionary<Guid, DeviceReading>();
        foreach (var device in devices)
        {
            var states = held.TryGetValue(device.LogicalDeviceId, out var set)
                ? set
                : await ReadStoredAsync(device, cancellationToken);
            var accepted = commands.GetValueOrDefault(device.LogicalDeviceId) ?? [];
            readings[device.LogicalDeviceId] = new DeviceReading(
                Overlaid(device, states), [.. accepted.OrderByDescending(command => command.IssuedAtUtc)], [],
                [
                    .. Finished.Where(finished => finished.LogicalDeviceId == device.LogicalDeviceId).Select(finished => finished.Command),
                    .. await ReadStoredCommandsAsync(device, cancellationToken),
                ]);
        }

        return readings;
    }

    public async Task<IReadOnlyList<DeviceReportAnswer>> ReportAsync(
        Guid logicalDeviceId, IReadOnlyList<DeviceReport> reports, CancellationToken cancellationToken)
    {
        ThrowIfTold();
        lock (gate)
        {
            reportCalls.Add((logicalDeviceId, [.. reports]));
        }

        if (Answering is { } answering)
        {
            await answering(logicalDeviceId).WaitAsync(cancellationToken);
        }

        lock (gate)
        {
            return [.. reports.Select(report => Take(logicalDeviceId, report))];
        }
    }

    public HeldSourceState? HeldState(Guid logicalDeviceId, Guid sourceId)
    {
        lock (gate)
        {
            return Known(logicalDeviceId, sourceId);
        }
    }

    public UnwrittenDeviceStates Unwritten()
    {
        ThrowIfTold();
        return new UnwrittenDeviceStates(unwritten.Values);
    }

    public Task AcceptedAsync(Guid logicalDeviceId, AcceptedDeviceCommand command)
    {
        ThrowIfTold();
        Accepted.Add((logicalDeviceId, command));
        commands[logicalDeviceId] = [.. commands.GetValueOrDefault(logicalDeviceId) ?? [], command];
        Accepting?.Invoke();
        return Task.CompletedTask;
    }

    public Task FinishedAsync(Guid logicalDeviceId, FinishedDeviceCommand command)
    {
        ThrowIfTold();
        Finished.Add((logicalDeviceId, command));
        return Finishing?.Invoke() ?? Task.CompletedTask;
    }

    public Task<IReadOnlyList<HeldSourceState>> AttachAsync(Guid logicalDeviceId, WaitingRun run)
    {
        ThrowIfTold();
        lock (gate)
        {
            Attached.Add((logicalDeviceId, run));
            return Task.FromResult<IReadOnlyList<HeldSourceState>>(held.GetValueOrDefault(logicalDeviceId) ?? []);
        }
    }

    public Task DetachAsync(Guid logicalDeviceId, Guid executionId, long waitSequence)
    {
        ThrowIfTold();
        lock (gate)
        {
            Detached.Add((logicalDeviceId, executionId, waitSequence));
        }

        return Task.CompletedTask;
    }

    public Task ResetAsync(IReadOnlyCollection<Guid> logicalDeviceIds)
    {
        ThrowIfTold();
        Resets.Add([.. logicalDeviceIds]);
        return Task.CompletedTask;
    }

    private DeviceReportAnswer Take(Guid logicalDeviceId, DeviceReport report)
    {
        if (NotMine.Contains((logicalDeviceId, report.SourceId)))
        {
            return new DeviceReportAnswer.NotMySource();
        }

        var previous = Known(logicalDeviceId, report.SourceId);
        if (previous?.ObservedAtUtc is { } heldInstant && report.ObservedAtUtc is { } reportedInstant && reportedInstant < heldInstant)
        {
            return new DeviceReportAnswer.OlderThanHeld();
        }

        var version = (previous?.StateVersion ?? 0) + 1;
        reported[(logicalDeviceId, report.SourceId)] = new HeldSourceState(
            report.SourceId, report.RawPayloadJson, report.TypedStateJson, report.CapturedAtUtc, report.ObservedAtUtc, version,
            report.ReportedAtUtc);
        return new DeviceReportAnswer.Accepted(version, previous?.TypedStateJson, []);
    }

    private HeldSourceState? Known(Guid logicalDeviceId, Guid sourceId) =>
        reported.GetValueOrDefault((logicalDeviceId, sourceId))
        ?? held.GetValueOrDefault(logicalDeviceId)?.FirstOrDefault(state => state.SourceId == sourceId);

    private HeldSourceState[] Overlaid(AskedDevice device, HeldSourceState[] states)
    {
        lock (gate)
        {
            var reportedHere = reported.Where(pair => pair.Key.LogicalDeviceId == device.LogicalDeviceId)
                .Select(pair => pair.Value)
                .ToArray();
            return [.. states.Where(state => reportedHere.All(newer => newer.SourceId != state.SourceId)), .. reportedHere];
        }
    }

    private void ThrowIfTold()
    {
        if (Failure is not null)
        {
            throw Failure;
        }
    }

    private async Task<HeldSourceState[]> ReadStoredAsync(AskedDevice device, CancellationToken cancellationToken)
    {
        if (stored is null)
        {
            return [];
        }

        await using var scope = stored.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var ids = device.SourceIds.ToArray();
        var rows = await database.DeviceCurrentStates.AsNoTracking()
            .Where(state => ids.Contains(state.DeviceSourceId))
            .ToListAsync(cancellationToken);
        return
        [
            .. rows.Select(row => new HeldSourceState(
                row.DeviceSourceId, TextOf(row.RawPayloadJson), TextOf(row.TypedStateJson),
                row.CapturedAtUtc, row.SourceObservedAtUtc, row.StateVersion)),
        ];
    }

    private async Task<FinishedDeviceCommand[]> ReadStoredCommandsAsync(AskedDevice device, CancellationToken cancellationToken)
    {
        if (stored is null || !HoldsStoredCommands)
        {
            return [];
        }

        await using var scope = stored.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await database.DeviceCommandLogs.AsNoTracking()
            .Where(row => row.LogicalDeviceId == device.LogicalDeviceId)
            .OrderByDescending(row => row.CreatedAtUtc)
            .Take(CommandLogResponses.Shown)
            .ToListAsync(cancellationToken);
        return [.. rows.Select(FinishedDeviceCommand.Of)];
    }

    private static string? TextOf(JsonDocument? document) => document?.RootElement.GetRawText();
}
