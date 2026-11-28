using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

namespace Reeve.Infrastructure.Cluster.ReplicaStatus;

public sealed class ReeveStatusTimingValidator : IValidateOptions<ClusterOptions>
{
    internal static readonly TimeSpan MinimumInterval = BoundedHealthReads.Budget + TimeSpan.FromSeconds(1);

    public ValidateOptionsResult Validate(string? name, ClusterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ActionTimeBudget is { } action && action < PluginHolderCallBudget.MinimumActionTimeBudget)
        {
            return ValidateOptionsResult.Fail(
                $"{ClusterOptions.SectionName}:{nameof(ClusterOptions.ActionTimeBudget)} ({action}) must be at least " +
                $"{PluginHolderCallBudget.MinimumActionTimeBudget.TotalSeconds:0} s: a plugin call forwarded to its connection-lease holder " +
                "waits this budget minus the relay's 2 s ask share, and needs at least a second of it.");
        }

        var setting = $"The status report interval ({options.StatusReportInterval}) is {ClusterOptions.SectionName}:{nameof(ClusterOptions.StatusReportInterval)}, " +
            $"which defaults to {ClusterOptions.SectionName}:{nameof(ClusterOptions.RenewInterval)} when unset; it must be ";
        if (options.StatusReportInterval * 2 > ReplicaRosterReader.ReportStaleAfter)
        {
            return ValidateOptionsResult.Fail(setting +
                $"at most half of {ReplicaRosterReader.ReportStaleAfter.TotalSeconds:0} s, the age past which a replica's status section no longer counts.");
        }

        return options.StatusReportInterval < MinimumInterval
            ? ValidateOptionsResult.Fail(setting +
                $"at least {MinimumInterval.TotalSeconds:0} s: the section reads the plugins' health for up to {BoundedHealthReads.Budget.TotalSeconds:0} s, " +
                "and a section not collected within the interval is dropped.")
            : ValidateOptionsResult.Success;
    }
}
