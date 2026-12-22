using Microsoft.Extensions.Options;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

public sealed class PluginHolderCallBudgetValidator : IValidateOptions<ClusterOptions>
{
    public ValidateOptionsResult Validate(string? name, ClusterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.ActionTimeBudget is { } action && action < PluginHolderCallBudget.MinimumActionTimeBudget
            ? ValidateOptionsResult.Fail(
                $"{ClusterOptions.SectionName}:{nameof(ClusterOptions.ActionTimeBudget)} ({action}) must be at least " +
                $"{PluginHolderCallBudget.MinimumActionTimeBudget.TotalSeconds:0} s: a plugin call forwarded to its connection-lease holder " +
                "waits this budget minus the relay's 2 s ask share, and needs at least a second of it.")
            : ValidateOptionsResult.Success;
    }
}
