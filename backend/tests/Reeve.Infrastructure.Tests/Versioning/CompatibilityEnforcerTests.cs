using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Versioning;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Versioning;

public class CompatibilityEnforcerTests
{
    private sealed class FakeAppVersion(SemVer v) : IAppVersionProvider
    {
        public string InformationalVersion => v.ToString();
        public SemVer Version => v;
    }

    private static CompatibilityEnforcer Make(string hostVersion, CompatibilityEnforcementMode mode)
    {
        SemVer.TryParse(hostVersion, out var v);
        var options = Options.Create(new CompatibilityOptions { CompatibilityEnforcement = mode });
        return new CompatibilityEnforcer(new FakeAppVersion(v), options);
    }

    [Fact]
    public void Unconstrained_is_allowed()
    {
        var enforcer = Make("1.0.0", CompatibilityEnforcementMode.Enforce);
        enforcer.Evaluate(CompatibilityRange.Parse(null, null), out var reason)
            .Should().Be(CompatibilityDecision.Allowed);
        reason.Should().BeNull();
    }

    [Fact]
    public void In_range_is_allowed()
    {
        var enforcer = Make("1.5.0", CompatibilityEnforcementMode.Enforce);
        enforcer.Evaluate(CompatibilityRange.Parse("1.0.0", "2.0.0"), out _)
            .Should().Be(CompatibilityDecision.Allowed);
    }

    [Fact]
    public void Out_of_range_blocks_in_enforce_mode()
    {
        var enforcer = Make("2.0.0", CompatibilityEnforcementMode.Enforce);
        enforcer.Evaluate(CompatibilityRange.Parse("1.0.0", "2.0.0"), out var reason)
            .Should().Be(CompatibilityDecision.Blocked);
        reason.Should().Contain("2.0.0");
    }

    [Fact]
    public void Out_of_range_warns_in_warn_mode()
    {
        var enforcer = Make("2.0.0", CompatibilityEnforcementMode.Warn);
        enforcer.Evaluate(CompatibilityRange.Parse("1.0.0", "2.0.0"), out var reason)
            .Should().Be(CompatibilityDecision.Warned);
        reason.Should().NotBeNull();
    }

    [Fact]
    public void Below_min_blocks_in_enforce_mode()
    {
        var enforcer = Make("0.9.0", CompatibilityEnforcementMode.Enforce);
        enforcer.Evaluate(CompatibilityRange.Parse("1.0.0", null), out _)
            .Should().Be(CompatibilityDecision.Blocked);
    }
}
