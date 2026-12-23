using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Automations.Reconciling;

namespace Reeve.Infrastructure.Automations.Matching;

internal sealed class AutomationTriggerIndexes(
    IConfigView<AutomationState> automations, ILogger<AutomationTriggerIndex> logger)
{
    private readonly ConditionalWeakTable<AutomationState, AutomationTriggerIndex> indexes = [];

    public AutomationTriggerIndex? TryGetCurrent() =>
        automations.TryGet() is { } state
            ? indexes.GetValue(state, loaded => AutomationTriggerIndex.Build(loaded, logger))
            : null;
}
