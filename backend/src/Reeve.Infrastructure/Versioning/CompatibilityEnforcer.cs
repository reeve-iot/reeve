using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Versioning;

public sealed class CompatibilityEnforcer(
    IAppVersionProvider appVersion,
    IOptions<CompatibilityOptions> options) : ICompatibilityEnforcer
{
    public CompatibilityEnforcementMode Mode => options.Value.CompatibilityEnforcement;

    public CompatibilityDecision Evaluate(CompatibilityRange range, out string? reason)
    {
        if (!range.IsConstrained || range.Includes(appVersion.Version))
        {
            reason = null;
            return CompatibilityDecision.Allowed;
        }

        var bounds = (range.MinInclusive, range.MaxExclusive) switch
        {
            ({ } min, { } max) => $">= {min} and < {max}",
            ({ } min, null) => $">= {min}",
            (null, { } max) => $"< {max}",
            _ => "any",
        };
        reason = $"requires host {bounds}; running host is {appVersion.Version}.";

        return Mode == CompatibilityEnforcementMode.Enforce
            ? CompatibilityDecision.Blocked
            : CompatibilityDecision.Warned;
    }
}
