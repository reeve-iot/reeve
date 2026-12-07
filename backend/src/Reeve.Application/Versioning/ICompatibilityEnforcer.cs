using Reeve.PluginPackaging;

namespace Reeve.Application.Versioning;

public enum CompatibilityEnforcementMode
{
    Enforce = 0,

    Warn = 1,
}

public enum CompatibilityDecision
{
    Allowed = 0,

    Warned = 1,

    Blocked = 2,
}

public interface ICompatibilityEnforcer
{
    CompatibilityEnforcementMode Mode { get; }

    CompatibilityDecision Evaluate(CompatibilityRange range, out string? reason);
}
