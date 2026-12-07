using Reeve.Application.Versioning;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class NoOpCompatibilityEnforcer : ICompatibilityEnforcer
{
    public CompatibilityEnforcementMode Mode => CompatibilityEnforcementMode.Warn;

    public CompatibilityDecision Evaluate(CompatibilityRange range, out string? reason)
    {
        reason = null;
        return CompatibilityDecision.Allowed;
    }
}
