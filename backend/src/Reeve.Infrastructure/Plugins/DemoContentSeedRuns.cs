using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using ReeveOwnedUnit = Reeve.Application.Abstractions.IOwnedUnit;

namespace Reeve.Infrastructure.Plugins;

public interface IDemoContentSeedRuns
{
    Task<DemoContentSeedStatusResponse> StartAsync(string runId, DemoContentTarget target, CancellationToken cancellationToken);

    Task<DemoContentSeedStatusResponse> GetAsync(string runId, CancellationToken cancellationToken);

    TimeSpan Retention { get; }
}

public sealed class DemoContentSeedRuns(
    IClusterCommands commands,
    IOptions<ClusterOptions> clusterOptions,
    ILogger<DemoContentSeedRuns> logger) : IDemoContentSeedRuns
{
    public const string Kind = "demo-content-seed";

    private static readonly TimeSpan StatusReadWait = TimeSpan.FromSeconds(2);

    public TimeSpan Retention => clusterOptions.Value.CommandRetention;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public async Task<DemoContentSeedStatusResponse> StartAsync(string runId, DemoContentTarget target, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(target, JsonOptions);
        var sent = await commands.SendDurableAsync(Kind, Kind, payload, runId, cancellationToken).ConfigureAwait(false);
        if (sent.Outcome == DurableSendOutcome.IdempotencyConflict)
        {
            logger.LogWarning("Demo-content run {RunId} already exists for another target; reporting that run.", runId);
        }

        return sent.State switch
        {
            DurableCommandState.Pending => new DemoContentSeedStatusResponse(runId, DemoContentSeedStates.Queued),
            DurableCommandState.Taken => new DemoContentSeedStatusResponse(runId, DemoContentSeedStates.Running),
            _ => await GetAsync(runId, cancellationToken).ConfigureAwait(false),
        };
    }

    public async Task<DemoContentSeedStatusResponse> GetAsync(string runId, CancellationToken cancellationToken)
    {
        var result = await commands.WaitAsync(Kind, Kind, runId, StatusReadWait, cancellationToken).ConfigureAwait(false);
        return ToStatus(runId, result);
    }

    internal static DemoContentSeedStatusResponse ToStatus(string runId, DurableCommandResult result) => result.Outcome switch
    {
        DurableCommandOutcome.Completed => FromSeedResult(runId, ReadResult(result.Result)),
        DurableCommandOutcome.Failed => new(runId, DemoContentSeedStates.Failed, "error",
            $"The demo-content run failed: {result.Error ?? "no reason was recorded"}"),
        DurableCommandOutcome.InDoubt => new(runId, DemoContentSeedStates.Failed, "interrupted",
            "The replica running the demo-content run stopped before it finished. Start it again."),
        DurableCommandOutcome.NoOwner => new(runId, DemoContentSeedStates.Failed, "notStarted",
            "No replica took the demo-content run in time, so it never ran. Start it again."),
        DurableCommandOutcome.Unfinished => new(runId,
            result.State == DurableCommandState.Taken ? DemoContentSeedStates.Running : DemoContentSeedStates.Queued),
        _ => new(runId, DemoContentSeedStates.None),
    };

    internal static DemoContentTarget ReadTarget(ReadOnlyMemory<byte> payload) =>
        JsonSerializer.Deserialize<DemoContentTarget>(payload.Span, JsonOptions)
        ?? throw new InvalidOperationException("The demo-content run carries no target.");

    internal static ReadOnlyMemory<byte> WriteResult(DemoSeedResult result) => JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions);

    private static DemoSeedResult ReadResult(ReadOnlyMemory<byte> bytes) =>
        JsonSerializer.Deserialize<DemoSeedResult>(bytes.Span, JsonOptions)
        ?? throw new InvalidOperationException("The demo-content run completed without a result.");

    private static DemoContentSeedStatusResponse FromSeedResult(string runId, DemoSeedResult result) => new(
        runId,
        result.Outcome == DemoSeedOutcome.Seeded ? DemoContentSeedStates.Succeeded : DemoContentSeedStates.Failed,
        JsonNamingPolicy.CamelCase.ConvertName(result.Outcome.ToString()),
        result.Describe(),
        result.DeviceCount);
}

public sealed partial class DemoContentSeedCommandHandler(
    IServiceScopeFactory scopeFactory,
    ILogger<DemoContentSeedCommandHandler> logger) : IDurableCommandHandler
{
    public async Task<ReadOnlyMemory<byte>> HandleAsync(DurableCommand command, CancellationToken cancellationToken)
    {
        var target = DemoContentSeedRuns.ReadTarget(command.Payload);
        await using var scope = scopeFactory.CreateAsyncScope();
        var seeder = scope.ServiceProvider.GetRequiredService<IDemoContentSeeder>();

        LogDemoContentRunStartedHome(logger, command.IdempotencyKey, target.HomeId);
        var result = await seeder.SeedAsync(target, cancellationToken).ConfigureAwait(false);
        if (logger.IsEnabled(LogLevel.Information))
        {
            var detail = result.Describe();
            LogDemoContentRunEnded(logger, command.IdempotencyKey, result.Outcome, detail);
        }

        try
        {
            await scope.ServiceProvider.GetRequiredService<IAuditWriter>().WriteAsync(new AuditEntry(
                ActorUserId: target.OwnerUserId,
                Action: "home.demo-content.seeded",
                EntityType: "Home",
                EntityId: target.HomeId,
                Metadata: new { runId = command.IdempotencyKey, outcome = result.Outcome.ToString(), detail = result.Detail }), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Auditing demo-content run {RunId} failed.", command.IdempotencyKey);
        }

        return DemoContentSeedRuns.WriteResult(result);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo-content run {RunId} started for home {HomeId}.")]
    private static partial void LogDemoContentRunStartedHome(ILogger logger, string runId, Guid homeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo-content run {RunId} ended {Outcome}: {Detail}")]
    private static partial void LogDemoContentRunEnded(ILogger logger, string runId, DemoSeedOutcome outcome, string detail);
}

public sealed class DemoContentSeedOwnedUnit : ReeveOwnedUnit
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
