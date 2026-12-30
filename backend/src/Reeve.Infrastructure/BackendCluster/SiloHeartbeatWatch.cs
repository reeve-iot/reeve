using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orleans;
using Orleans.Configuration;
using Orleans.Runtime;
using Orleans.Runtime.MembershipService;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed partial class SiloHeartbeatWatch(
    ILocalSiloDetails self,
    IMembershipTable table,
    IClusterMembershipService membership,
    TimeProvider time,
    ILogger<SiloHeartbeatWatch> logger) : ILifecycleParticipant<ISiloLifecycle>, IDisposable
{
    public const int SilentRounds = 4;

    public static readonly TimeSpan Period = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan RoundBudget = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan MayStillWrite = (SilentRounds * Period) - RoundBudget;

    private const int AnswerSeconds = 5;

    private readonly string? build = BackendSiloName.Parse(self.Name)?.Build;
    private readonly CancellationTokenSource stopping = new();
    private Dictionary<SiloAddress, Heartbeat> peers = [];
    private DateTime? ownWrittenAt;
    private Task watching = Task.CompletedTask;
    private bool tableReady;

    public static SiloHeartbeatWatch Over(IServiceProvider silo, string connectionString)
    {
        var ownConnections = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            Timeout = AnswerSeconds,
            CommandTimeout = AnswerSeconds,
        }.ConnectionString;
        return new SiloHeartbeatWatch(
            silo.GetRequiredService<ILocalSiloDetails>(),
            ActivatorUtilities.CreateInstance<AdoNetClusteringTable>(
                silo,
                Options.Create(new AdoNetClusteringSiloOptions { Invariant = BackendSilo.AdoNetInvariant, ConnectionString = ownConnections })),
            silo.GetRequiredService<IClusterMembershipService>(),
            TimeProvider.System,
            silo.GetRequiredService<ILogger<SiloHeartbeatWatch>>());
    }

    public void Participate(ISiloLifecycle lifecycle) =>
        lifecycle.Subscribe(nameof(SiloHeartbeatWatch), ServiceLifecycleStage.Active, StartAsync, StopAsync);

    public void Dispose() => stopping.Dispose();

    internal async Task RoundAsync(CancellationToken cancellationToken)
    {
        using var budget = new CancellationTokenSource(RoundBudget, time);
        using var round = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            if (!tableReady)
            {
                await table.InitializeMembershipTableAsync(false, round.Token).ConfigureAwait(false);
                tableReady = true;
            }

            var members = await table.ReadAllAsync(round.Token).ConfigureAwait(false);
            var entries = members.Members.Select(member => member.Item1).ToList();
            var writtenAt = entries.Find(entry => entry.SiloAddress.Equals(self.SiloAddress))?.IAmAliveTime;
            var writes = writtenAt != ownWrittenAt;
            ownWrittenAt = writtenAt;
            if (!writes)
            {
                peers = [];
                LogDoesNotWrite(logger);
                return;
            }

            peers = entries
                .Where(entry => entry.Status == SiloStatus.Active && !entry.SiloAddress.Equals(self.SiloAddress) && BackendSiloName.Parse(entry.SiloName)?.Build == build)
                .ToDictionary(entry => entry.SiloAddress, Judge);
            foreach (var (silo, _) in peers.Where(peer => peer.Value.Silent >= SilentRounds))
            {
                LogSilent(logger, silo);
                await membership.TryKill(silo).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            peers = [];
            LogRoundFailed(logger, exception);
        }
    }

    private Heartbeat Judge(MembershipEntry entry) =>
        peers.TryGetValue(entry.SiloAddress, out var last) && last.WrittenAt == entry.IAmAliveTime
            ? last with { Silent = last.Silent + 1 }
            : new Heartbeat(entry.IAmAliveTime, 0);

    private Task StartAsync(CancellationToken cancellationToken)
    {
        var token = stopping.Token;
        watching = Task.Run(() => WatchAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task StopAsync(CancellationToken cancellationToken)
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        await watching.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(Period, time);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            await RoundAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record Heartbeat(DateTime WrittenAt, int Silent);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The replica at {Silo} no longer writes to the membership table, which this replica reaches: it is cut off from the database and is declared dead.")]
    private static partial void LogSilent(ILogger logger, SiloAddress silo);

    [LoggerMessage(Level = LogLevel.Debug, Message = "This replica did not write to the membership table since the last look; it judges no other replica until it does.")]
    private static partial void LogDoesNotWrite(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "This replica did not reach the membership table; it judges no other replica until it does.")]
    private static partial void LogRoundFailed(ILogger logger, Exception exception);
}
