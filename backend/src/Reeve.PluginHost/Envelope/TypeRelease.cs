using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol;

namespace Reeve.PluginHost.Envelope;

internal abstract record SiloRelease(SiloAddress Silo)
{
    public sealed record Released(SiloAddress Silo) : SiloRelease(Silo);

    public sealed record Departed(SiloAddress Silo) : SiloRelease(Silo);

    public sealed record Failed(SiloAddress Silo, string Reason) : SiloRelease(Silo);
}

internal interface IActiveSilos
{
    IReadOnlyList<SiloAddress> Active();

    bool IsActive(SiloAddress silo);
}

internal interface ISiloReleases
{
    Task<CallResult> ReleaseAsync(SiloAddress silo, string pluginTypeId, TimeSpan deadline, CancellationToken cancellationToken);
}

internal sealed class ClusterSilos(IClusterMembershipService membership) : IActiveSilos
{
    public IReadOnlyList<SiloAddress> Active() =>
        [.. membership.CurrentSnapshot.Members.Values.Where(member => member.Status == SiloStatus.Active).Select(member => member.SiloAddress)];

    public bool IsActive(SiloAddress silo) =>
        membership.CurrentSnapshot.Members.TryGetValue(silo, out var member) && member.Status == SiloStatus.Active;
}

internal sealed class GrainSiloReleases(IGrainFactory grains, TimeProvider clock) : ISiloReleases
{
    public Task<CallResult> ReleaseAsync(SiloAddress silo, string pluginTypeId, TimeSpan deadline, CancellationToken cancellationToken)
    {
        var grain = grains.GetGrain<ISiloTypeReleaseGrain>(silo.ToParsableString());
        return EnvelopeSend.RunAsync(_ => ReleaseAsync(grain, pluginTypeId), deadline, clock, cancellationToken);
    }

    private static async Task<CallResult> ReleaseAsync(ISiloTypeReleaseGrain grain, string pluginTypeId)
    {
        try
        {
            return await grain.Release(pluginTypeId).ConfigureAwait(false);
        }
        catch (SiloHoldsNoReleaseGrainException)
        {
            return new CallResult.NotRunning();
        }
    }
}

internal sealed partial class TypeReleaseFanOut(IActiveSilos silos, ISiloReleases releases, ILogger logger)
{
    public static readonly TimeSpan Bound = PoolDeadlines.Health;

    public async Task<IReadOnlyList<SiloRelease>> RunAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        await Task.WhenAll(silos.Active().Select(silo => ReleaseOnAsync(silo, pluginTypeId, cancellationToken))).ConfigureAwait(false);

    public async Task EnsureAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var outcomes = await RunAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
        var failed = outcomes.OfType<SiloRelease.Failed>().ToList();
        foreach (var outcome in outcomes)
        {
            Log(outcome, pluginTypeId);
        }

        if (failed.Count > 0)
        {
            throw new InvalidOperationException($"The plugin type {pluginTypeId} was not released on {failed.Count} of {outcomes.Count} silos of the pool; it stays loaded there until the silo restarts.");
        }
    }

    private async Task<SiloRelease> ReleaseOnAsync(SiloAddress silo, string pluginTypeId, CancellationToken cancellationToken) =>
        Settle(silo, await releases.ReleaseAsync(silo, pluginTypeId, Bound, cancellationToken).ConfigureAwait(false));

    private SiloRelease Settle(SiloAddress silo, CallResult result) => result switch
    {
        CallResult.Ok => new SiloRelease.Released(silo),
        CallResult.Failed failed => new SiloRelease.Failed(silo, failed.Fault.Message),
        CallResult.NotRunning => Unanswered(silo, "the silo holds no release grain"),
        CallResult.Unreachable => Unanswered(silo, "the silo could not be reached"),
        CallResult.Unconfirmed => Unanswered(silo, "the silo did not confirm the release in time"),
        _ => throw new InvalidOperationException($"The call result {result.GetType().Name} is not a known case."),
    };

    private SiloRelease Unanswered(SiloAddress silo, string reason) =>
        silos.IsActive(silo) ? new SiloRelease.Failed(silo, reason) : new SiloRelease.Departed(silo);

    private void Log(SiloRelease outcome, string pluginTypeId)
    {
        switch (outcome)
        {
            case SiloRelease.Released:
                break;
            case SiloRelease.Departed departed:
                LogDeparted(logger, departed.Silo.ToString(), pluginTypeId);
                break;
            case SiloRelease.Failed failed:
                LogFailed(logger, failed.Silo.ToString(), pluginTypeId, failed.Reason);
                break;
            default:
                throw new InvalidOperationException($"The silo release {outcome.GetType().Name} is not a known case.");
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The silo {Silo} left the pool while the plugin type {PluginTypeId} was being released; it holds nothing to release.")]
    private static partial void LogDeparted(ILogger logger, string silo, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The silo {Silo} did not release the plugin type {PluginTypeId}: {Reason}.")]
    private static partial void LogFailed(ILogger logger, string silo, string pluginTypeId, string reason);
}
