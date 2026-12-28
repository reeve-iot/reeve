using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Tests.Shared;

internal sealed class FakeLiveDeviceStates(IServiceScopeFactory? stored = null) : ILiveDeviceStates
{
    private readonly Dictionary<Guid, HeldSourceState[]> held = [];
    private readonly Dictionary<Guid, AcceptedDeviceCommand[]> commands = [];
    private readonly Dictionary<(Guid SourceId, Guid LogicalDeviceId), DeviceStateRow> unwritten = [];

    public List<AskedDevice[]> Reads { get; } = [];

    public List<(Guid LogicalDeviceId, AcceptedDeviceCommand Command)> Accepted { get; } = [];

    public List<Guid[]> Resets { get; } = [];

    public Exception? Failure { get; set; }

    public void Hold(Guid logicalDeviceId, params HeldSourceState[] states) => held[logicalDeviceId] = states;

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
                states, [.. accepted.OrderByDescending(command => command.IssuedAtUtc)]);
        }

        return readings;
    }

    public Task<IReadOnlyList<DeviceReportAnswer>> ReportAsync(
        Guid logicalDeviceId, IReadOnlyList<DeviceReport> reports, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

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
        return Task.CompletedTask;
    }

    public Task ResetAsync(IReadOnlyCollection<Guid> logicalDeviceIds)
    {
        ThrowIfTold();
        Resets.Add([.. logicalDeviceIds]);
        return Task.CompletedTask;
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

    private static string? TextOf(JsonDocument? document) => document?.RootElement.GetRawText();
}
