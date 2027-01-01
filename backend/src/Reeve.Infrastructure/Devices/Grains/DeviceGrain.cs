using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Devices.Grains;

[KeepAlive, PreferLocalPlacement]
internal sealed partial class DeviceGrain(
    DeviceWakeLoader wakes,
    IApplicationClock clock,
    DeviceStateWriter writer,
    ISiloStatusOracle silos,
    ILogger<DeviceGrain> logger) : Grain, IDeviceGrain, IGrainMigrationParticipant
{
    internal const long VersionLeap = 1L << 20;

    private static readonly TimeSpan CommandsHeldFor = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan FinishedCommandsHeldFor = TimeSpan.FromSeconds(10);

    private const int FinishedCommandsHeld = 20;

    private const string CarriedState = "device";

    internal static readonly TimeSpan MigrationStoreWait = TimeSpan.FromSeconds(1);

    private readonly Dictionary<Guid, Source> sources = [];
    private readonly Dictionary<Guid, WaitingRun> waiting = [];
    private readonly List<(AcceptedDeviceCommand Command, long ArrivedAt)> commands = [];
    private readonly List<(FinishedDeviceCommand Command, long ArrivedAt)> finished = [];
    private bool rehydrated;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        if (rehydrated)
        {
            return;
        }

        var wake = await wakes.LoadAsync(this.GetPrimaryKey(), cancellationToken);
        Learn(wake.Sources);
        foreach (var run in wake.Runs.Waiting)
        {
            waiting[run.ExecutionId] = run;
        }

        foreach (var run in wake.Runs.Undeclared)
        {
            LogPropertyNotDeclared(logger, run, this.GetPrimaryKey());
        }
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        if (reason.ReasonCode != DeactivationReasonCode.Migrating)
        {
            await StoreHeldAsync(cancellationToken);
            return;
        }

        using var elapsed = new CancellationTokenSource(MigrationStoreWait, clock.Time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, elapsed.Token);
        await StoreHeldAsync(bounded.Token);
    }

    public void OnDehydrate(IDehydrationContext dehydrationContext)
    {
        var deviceId = this.GetPrimaryKey();
        var unwritten = writer.Unwritten();
        dehydrationContext.TryAddValue(CarriedState, new DeviceGrainState(
            [.. sources.Select(source => new CarriedSource(
                source.Key, source.Value.Version, source.Value.State,
                source.Value.Unstored || unwritten.TryGet(source.Key, deviceId, out _)))],
            [.. waiting.Values],
            [.. commands.Select(held => new CarriedCommand(held.Command, clock.Time.GetElapsedTime(held.ArrivedAt)))],
            [.. finished.Select(held => new CarriedFinishedCommand(held.Command, clock.Time.GetElapsedTime(held.ArrivedAt)))]));
    }

    public void OnRehydrate(IRehydrationContext rehydrationContext)
    {
        if (!rehydrationContext.TryGetValue(CarriedState, out DeviceGrainState? carried))
        {
            return;
        }

        foreach (var source in carried.Sources)
        {
            sources[source.SourceId] = new Source(source.Version, source.State, source.Unstored);
        }

        foreach (var run in carried.Waiting)
        {
            waiting[run.ExecutionId] = run;
        }

        commands.AddRange(carried.Commands.Select(held => (held.Command, ArrivalOf(held.Age))));
        finished.AddRange(carried.Finished.Select(held => (held.Command, ArrivalOf(held.Age))));
        rehydrated = true;
    }

    public async Task<DeviceReportAnswer[]> ReportAsync(DeviceReport[] reports)
    {
        if (reports.Any(report => !sources.ContainsKey(report.SourceId)))
        {
            await LearnSourcesAsync();
        }

        var answers = new DeviceReportAnswer[reports.Length];
        for (var index = 0; index < reports.Length; index++)
        {
            answers[index] = sources.TryGetValue(reports[index].SourceId, out var source)
                ? Take(reports[index], source)
                : new DeviceReportAnswer.NotMySource();
        }

        FollowTaker(reports, answers);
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
            await LearnSourcesAsync();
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
            await writer.FlushAsync(cancellationToken).WaitAsync(cancellationToken);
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

    private void FollowTaker(DeviceReport[] reports, DeviceReportAnswer[] answers)
    {
        var taker = reports.Zip(answers)
            .Where(pair => pair.Second is DeviceReportAnswer.Accepted)
            .Select(pair => pair.First.TakenBy)
            .LastOrDefault(silo => silo is not null);
        if (taker is null || taker.Equals(silos.SiloAddress) || silos.GetApproximateSiloStatus(taker) != SiloStatus.Active)
        {
            return;
        }

        RequestContext.Set(IPlacementDirector.PlacementHintKey, taker);
        try
        {
            MigrateOnIdle();
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    private long ArrivalOf(TimeSpan age) =>
        clock.Time.GetTimestamp() - (long)(age.TotalSeconds * clock.Time.TimestampFrequency);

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
            changed || source.Unstored);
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

    private async Task LearnSourcesAsync() =>
        Learn((await wakes.LoadSourcesAsync(this.GetPrimaryKey(), CancellationToken.None)).Sources);

    private void Learn(StoredDeviceSource[] stored)
    {
        foreach (var row in stored)
        {
            if (sources.ContainsKey(row.SourceId))
            {
                continue;
            }

            var version = row.StateVersion + VersionLeap;
            sources.Add(row.SourceId, new Source(version, row.CapturedAtUtc is { } capturedAtUtc
                ? new HeldSourceState(
                    row.SourceId, row.RawPayloadJson, row.TypedStateJson, capturedAtUtc, row.ObservedAtUtc, version)
                : null));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The states of device {DeviceId} could not be stored before its grain ended.")]
    private static partial void LogEndsWithoutStore(ILogger logger, Exception exception, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The workflow run {ExecutionId} waits on a property of device {DeviceId} that is not declared any more; it ends at its timeout.")]
    private static partial void LogPropertyNotDeclared(ILogger logger, Guid executionId, Guid deviceId);

    private sealed record Source(long Version, HeldSourceState? State, bool Unstored = false);
}
