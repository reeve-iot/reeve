using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Placement;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Devices.Grains;

[KeepAlive, PreferLocalPlacement]
internal sealed partial class DeviceGrain(
    IApplicationScopes scopes,
    IApplicationClock clock,
    DeviceStateWriter writer,
    IMachineRunStore runs,
    ILogger<DeviceGrain> logger) : Grain, IDeviceGrain
{
    internal const long VersionLeap = 1L << 20;

    private static readonly TimeSpan CommandsHeldFor = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan FinishedCommandsHeldFor = TimeSpan.FromSeconds(10);

    private const int FinishedCommandsHeld = 20;

    private readonly Dictionary<Guid, Source> sources = [];
    private readonly Dictionary<Guid, WaitingRun> waiting = [];
    private readonly List<(AcceptedDeviceCommand Command, long ArrivedAt)> commands = [];
    private readonly List<(FinishedDeviceCommand Command, long ArrivedAt)> finished = [];

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        await LearnSourcesAsync(cancellationToken);
        foreach (var run in await StoredWaitingRuns.ReadAsync(runs, scopes, this.GetPrimaryKey(), logger, cancellationToken))
        {
            waiting[run.ExecutionId] = run;
        }
    }

    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken) =>
        StoreHeldAsync(cancellationToken);

    public async Task<DeviceReportAnswer[]> ReportAsync(DeviceReport[] reports)
    {
        if (reports.Any(report => !sources.ContainsKey(report.SourceId)))
        {
            await LearnSourcesAsync(CancellationToken.None);
        }

        var answers = new DeviceReportAnswer[reports.Length];
        for (var index = 0; index < reports.Length; index++)
        {
            answers[index] = sources.TryGetValue(reports[index].SourceId, out var source)
                ? Take(reports[index], source)
                : new DeviceReportAnswer.NotMySource();
        }

        return answers;
    }

    public Task AcceptedAsync(AcceptedDeviceCommand command)
    {
        ForgetExpiredCommands();
        commands.Add((command, clock.Time.GetTimestamp()));
        return Task.CompletedTask;
    }

    public Task FinishedAsync(FinishedDeviceCommand command)
    {
        ForgetExpiredCommands();
        finished.Add((command, clock.Time.GetTimestamp()));
        if (finished.Count > FinishedCommandsHeld)
        {
            finished.RemoveAt(0);
        }

        return Task.CompletedTask;
    }

    public async Task<DeviceReading> ReadAsync(Guid[] sourceIds)
    {
        if (sourceIds.Any(sourceId => !sources.ContainsKey(sourceId)))
        {
            await LearnSourcesAsync(CancellationToken.None);
        }

        ForgetExpiredCommands();
        return new DeviceReading(
            HeldStates(),
            [.. commands.Select(held => held.Command).OrderByDescending(command => command.IssuedAtUtc)],
            [.. waiting.Values],
            [.. finished.Select(held => held.Command)]);
    }

    public Task<HeldSourceState[]> AttachAsync(WaitingRun run)
    {
        if (!waiting.TryGetValue(run.ExecutionId, out var held) || run.WaitSequence >= held.WaitSequence)
        {
            waiting[run.ExecutionId] = run;
        }

        return Task.FromResult(HeldStates());
    }

    public Task DetachAsync(Guid executionId, long waitSequence)
    {
        if (waiting.TryGetValue(executionId, out var held) && held.WaitSequence == waitSequence)
        {
            waiting.Remove(executionId);
        }

        return Task.CompletedTask;
    }

    public async Task ResetAsync()
    {
        await StoreHeldAsync(CancellationToken.None);
        DeactivateOnIdle();
    }

    private async Task StoreHeldAsync(CancellationToken cancellationToken)
    {
        try
        {
            await writer.FlushAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            var deviceId = this.GetPrimaryKey();
            var unwritten = writer.Unwritten();
            if (sources.Keys.Any(sourceId => unwritten.TryGet(sourceId, deviceId, out _)))
            {
                LogEndsWithoutStore(logger, exception, deviceId);
            }
        }
    }

    private DeviceReportAnswer Take(DeviceReport report, Source source)
    {
        var held = source.State;
        if (held?.ObservedAtUtc is { } heldInstant && report.ObservedAtUtc is { } reportedInstant && reportedInstant < heldInstant)
        {
            return new DeviceReportAnswer.OlderThanHeld();
        }

        var changed = !DeviceStateChange.SameRawPayload(held?.RawPayloadJson, report.RawPayloadJson)
            || !DeviceStateChange.SameTypedState(held?.TypedStateJson, report.TypedStateJson);
        var version = source.Version + 1;
        sources[report.SourceId] = new Source(version, new HeldSourceState(
            report.SourceId, report.RawPayloadJson, report.TypedStateJson, report.CapturedAtUtc, report.ObservedAtUtc, version,
            report.ReportedAtUtc));
        writer.Offer(
            new DeviceStateRow(
                report.SourceId, this.GetPrimaryKey(), report.RawPayloadJson, report.TypedStateJson,
                report.CapturedAtUtc, report.ObservedAtUtc, version),
            changed);
        return new DeviceReportAnswer.Accepted(
            version,
            held?.TypedStateJson,
            [.. waiting.Values.Where(run => report.Properties.Contains(run.Property, StringComparer.Ordinal))]);
    }

    private HeldSourceState[] HeldStates() => [.. sources.Values.Select(source => source.State).OfType<HeldSourceState>()];

    private void ForgetExpiredCommands()
    {
        commands.RemoveAll(held => clock.Time.GetElapsedTime(held.ArrivedAt) >= CommandsHeldFor);
        finished.RemoveAll(held => clock.Time.GetElapsedTime(held.ArrivedAt) >= FinishedCommandsHeldFor);
    }

    private async Task LearnSourcesAsync(CancellationToken cancellationToken)
    {
        var deviceId = this.GetPrimaryKey();
        await using var scope = scopes.Open();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var stored = await database.DeviceSources
            .AsNoTracking()
            .Where(source => source.LogicalDeviceId == deviceId)
            .Select(source => new
            {
                source.Id,
                RawPayload = source.CurrentState!.RawPayloadJson,
                TypedState = source.CurrentState.TypedStateJson,
                CapturedAtUtc = (DateTimeOffset?)source.CurrentState.CapturedAtUtc,
                ObservedAtUtc = source.CurrentState.SourceObservedAtUtc,
                StateVersion = (long?)source.CurrentState.StateVersion,
            })
            .ToListAsync(cancellationToken);

        foreach (var row in stored)
        {
            using var rawPayload = row.RawPayload;
            using var typedState = row.TypedState;
            if (sources.ContainsKey(row.Id))
            {
                continue;
            }

            var version = (row.StateVersion ?? 0) + VersionLeap;
            sources.Add(row.Id, new Source(version, row.CapturedAtUtc is { } capturedAtUtc
                ? new HeldSourceState(row.Id, TextOf(rawPayload), TextOf(typedState), capturedAtUtc, row.ObservedAtUtc, version)
                : null));
        }
    }

    private static string? TextOf(JsonDocument? document) => document?.RootElement.GetRawText();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The states of device {DeviceId} could not be stored before its grain ended; the next one starts from the stored ones.")]
    private static partial void LogEndsWithoutStore(ILogger logger, Exception exception, Guid deviceId);

    private sealed record Source(long Version, HeldSourceState? State);
}
