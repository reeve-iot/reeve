using AwesomeAssertions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class TypelessMatcherTests
{
    private static DiscoveredCandidate Candidate(string type, params (string Key, object? Value)[] meta)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in meta) dict[k] = v;
        return new DiscoveredCandidate(type, $"{type}-id", null, dict);
    }

    [Fact]
    public void Typeless_matcher_matches_arbitrary_candidate_type_by_criteria()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher(
                PluginTypeId: "esphome",
                Type: null,
                Criteria: new Dictionary<string, string> { ["oui"] = "AABBCC" },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var candidate = Candidate("unifi", ("oui", "AABBCC"), ("hostname", "porch"));

        index.Match(candidate).Should().Be("esphome");
    }

    [Fact]
    public void Typeless_matcher_is_case_insensitive_on_values()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher("esphome", null,
                new Dictionary<string, string> { ["oui"] = "aabbcc" }, Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var candidate = Candidate("unifi", ("oui", "AABBCC"));

        index.Match(candidate).Should().Be("esphome");
    }

    [Fact]
    public void Typeless_matcher_does_not_match_candidate_lacking_the_criterion_key()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher("esphome", null,
                new Dictionary<string, string> { ["oui"] = "AABBCC" }, Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var candidate = Candidate("mdns", ("serviceType", "_esphomelib._tcp.local"));

        index.Match(candidate).Should().BeNull();
    }

    [Fact]
    public void Typeless_matcher_requires_all_criteria()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher("esphome", null,
                new Dictionary<string, string> { ["oui"] = "AABBCC", ["vendor"] = "Espressif" },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var candidate = Candidate("unifi", ("oui", "AABBCC"));

        index.Match(candidate).Should().BeNull();
    }

    [Fact]
    public void Typeless_matcher_matches_when_all_criteria_present()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher("esphome", null,
                new Dictionary<string, string> { ["oui"] = "AABBCC", ["vendor"] = "Espressif" },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var candidate = Candidate("unifi", ("oui", "AABBCC"), ("vendor", "Espressif"));

        index.Match(candidate).Should().Be("esphome");
    }

    [Fact]
    public void Typed_mdns_matcher_still_matches_an_mdns_candidate()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher("esphome", "mdns",
                new Dictionary<string, string> { ["serviceType"] = "_esphomelib._tcp.local" },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var candidate = Candidate("mdns", ("serviceType", "_esphomelib._tcp.local"));

        index.Match(candidate).Should().Be("esphome");
    }

    [Fact]
    public void Typed_ssdp_matcher_does_not_match_a_unifi_candidate()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher("hue", "ssdp",
                new Dictionary<string, string> { ["deviceType"] = "upnp:rootdevice" },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var candidate = Candidate("unifi", ("deviceType", "upnp:rootdevice"));

        index.Match(candidate).Should().BeNull();
    }

    [Fact]
    public void Typed_matcher_wins_over_typeless_for_the_candidate_type()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher("typed-plugin", "mdns",
                new Dictionary<string, string> { ["serviceType"] = "_esphomelib._tcp.local" },
                Prefill: null),
            new DiscoveryMatcher("typeless-plugin", null,
                new Dictionary<string, string> { ["serviceType"] = "_esphomelib._tcp.local" },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var candidate = Candidate("mdns", ("serviceType", "_esphomelib._tcp.local"));

        index.Match(candidate).Should().Be("typed-plugin");
    }

    [Fact]
    public void Typed_matcher_wins_over_typeless_even_when_typeless_is_declared_first()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher("typeless-plugin", null,
                new Dictionary<string, string> { ["serviceType"] = "_esphomelib._tcp.local" },
                Prefill: null),
            new DiscoveryMatcher("typed-plugin", "mdns",
                new Dictionary<string, string> { ["serviceType"] = "_esphomelib._tcp.local" },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var candidate = Candidate("mdns", ("serviceType", "_esphomelib._tcp.local"));

        index.Match(candidate).Should().Be("typed-plugin");
    }

    [Fact]
    public void MatchWithPrefill_returns_prefill_for_a_typeless_match()
    {
        var prefill = new Dictionary<string, string> { ["host"] = "$candidate.metadata.address" };
        var matchers = new[]
        {
            new DiscoveryMatcher("esphome", null,
                new Dictionary<string, string> { ["oui"] = "AABBCC" }, Prefill: prefill),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var candidate = Candidate("unifi", ("oui", "AABBCC"));

        var result = index.MatchWithPrefill(candidate);

        result.Should().NotBeNull();
        result!.Value.PluginTypeId.Should().Be("esphome");
        result.Value.Prefill.Should().BeSameAs(prefill);
    }

    [Fact]
    public void Whitespace_type_is_treated_as_typeless()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher("esphome", "   ",
                new Dictionary<string, string> { ["oui"] = "AABBCC" }, Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        index.ByType.Should().BeEmpty();
        index.Match(Candidate("unifi", ("oui", "AABBCC"))).Should().Be("esphome");
    }

    [Fact]
    public void Validate_accepts_typeless_matcher_with_non_empty_criteria()
    {
        var matcher = new PluginDiscoveryMatcher(Type: null,
            new Dictionary<string, string> { ["oui"] = "AABBCC" });
        var factory = new StubFactory([matcher]);

        Reeve.Infrastructure.Tests.Plugins.FactoryValidation.Validate(factory).Should().BeEmpty();
    }

    [Fact]
    public void Validate_rejects_matcher_with_empty_criteria_even_when_typeless()
    {
        var matcher = new PluginDiscoveryMatcher(Type: null, new Dictionary<string, string>());
        var factory = new StubFactory([matcher]);

        Reeve.Infrastructure.Tests.Plugins.FactoryValidation.Validate(factory)
            .Should().ContainSingle(e => e.Contains("discoveryMatchers[0]") && e.Contains("criteria"));
    }

    [Fact]
    public void Validate_still_rejects_a_non_empty_unknown_type()
    {
        var matcher = new PluginDiscoveryMatcher("snmp",
            new Dictionary<string, string> { ["oid"] = "1.3.6.1" });
        var factory = new StubFactory([matcher]);

        Reeve.Infrastructure.Tests.Plugins.FactoryValidation.Validate(factory)
            .Should().ContainSingle(e => e.Contains("discoveryMatchers[0]") && e.Contains("snmp"));
    }

    private sealed class StubFactory(IReadOnlyList<PluginDiscoveryMatcher> matchers) : IPluginFactory
    {
        public string PluginTypeId => "stub-plugin";
        public string DisplayName => "Stub Plugin";
        public string Description => "Stub";
        public PluginCategory Category => PluginCategory.Output;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers => matchers;
        public IReadOnlyList<string> RequestedPermissions => [];
        public IReadOnlyList<string> RequestedDeviceTypes => [];
        public IReadOnlyList<string> RequestedHosts => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
            => throw new NotSupportedException();
    }
}
