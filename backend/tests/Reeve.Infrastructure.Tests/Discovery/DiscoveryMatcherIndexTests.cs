using AwesomeAssertions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DiscoveryMatcherIndexTests
{
    [Fact]
    public void Match_returns_first_matching_plugin_by_declaration_order()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher(
                PluginTypeId: "esphome-v1",
                Type: "mdns",
                Criteria: new Dictionary<string, string> { { "serviceType", "_esphomelib._tcp.local" } },
                Prefill: null),
            new DiscoveryMatcher(
                PluginTypeId: "esphome-v2",
                Type: "mdns",
                Criteria: new Dictionary<string, string> { { "serviceType", "_esphomelib._tcp.local" } },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);
        var candidate = new DiscoveredCandidate(
            Type: "mdns",
            Identifier: "kitchen-light._esphomelib._tcp.local",
            SuggestedPluginTypeId: null,
            Metadata: new Dictionary<string, object?>
            {
                { "serviceType", "_esphomelib._tcp.local" },
                { "host", "192.168.1.100" }
            });

        var result = index.Match(candidate);

        result.Should().Be("esphome-v1");
    }

    [Fact]
    public void Match_returns_null_when_no_matcher_matches()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher(
                PluginTypeId: "esphome",
                Type: "mdns",
                Criteria: new Dictionary<string, string> { { "serviceType", "_esphomelib._tcp.local" } },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);
        var candidate = new DiscoveredCandidate(
            Type: "mdns",
            Identifier: "hue-bridge._hap._tcp.local",
            SuggestedPluginTypeId: null,
            Metadata: new Dictionary<string, object?>
            {
                { "serviceType", "_hap._tcp.local" },
                { "host", "192.168.1.101" }
            });

        var result = index.Match(candidate);

        result.Should().BeNull();
    }

    [Fact]
    public void Match_respects_case_insensitivity_for_serviceType()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher(
                PluginTypeId: "esphome",
                Type: "mdns",
                Criteria: new Dictionary<string, string> { { "serviceType", "_esphomelib._tcp.local" } },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);
        var candidate = new DiscoveredCandidate(
            Type: "mdns",
            Identifier: "device._ESPHOMELIB._TCP.LOCAL",
            SuggestedPluginTypeId: null,
            Metadata: new Dictionary<string, object?>
            {
                { "serviceType", "_ESPHOMELIB._TCP.LOCAL" },
                { "host", "192.168.1.100" }
            });

        var result = index.Match(candidate);

        result.Should().Be("esphome");
    }

    [Fact]
    public void MatchWithPrefill_includes_prefill_spec_from_matcher()
    {
        var prefill = new Dictionary<string, string>
        {
            { "host", "$candidate.metadata.host" },
            { "port", "$candidate.metadata.port" }
        };
        var matchers = new[]
        {
            new DiscoveryMatcher(
                PluginTypeId: "esphome",
                Type: "mdns",
                Criteria: new Dictionary<string, string> { { "serviceType", "_esphomelib._tcp.local" } },
                Prefill: prefill),
        };
        var index = new DiscoveryMatcherIndex(matchers);
        var candidate = new DiscoveredCandidate(
            Type: "mdns",
            Identifier: "device._esphomelib._tcp.local",
            SuggestedPluginTypeId: null,
            Metadata: new Dictionary<string, object?>
            {
                { "serviceType", "_esphomelib._tcp.local" },
                { "host", "192.168.1.100" },
                { "port", 6053 }
            });

        var result = index.MatchWithPrefill(candidate);

        result.Should().NotBeNull();
        result?.PluginTypeId.Should().Be("esphome");
        result?.Prefill.Should().BeSameAs(prefill);
    }

    [Fact]
    public void Match_filters_by_provider_type()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher(
                PluginTypeId: "esphome",
                Type: "mdns",
                Criteria: new Dictionary<string, string> { { "serviceType", "_esphomelib._tcp.local" } },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);
        var candidate = new DiscoveredCandidate(
            Type: "ssdp",
            Identifier: "device-uuid",
            SuggestedPluginTypeId: null,
            Metadata: new Dictionary<string, object?> { });

        var result = index.Match(candidate);

        result.Should().BeNull();
    }

    [Fact]
    public void Match_all_matchers_criteria_must_match()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher(
                PluginTypeId: "plugin1",
                Type: "mdns",
                Criteria: new Dictionary<string, string>
                {
                    { "serviceType", "_esphomelib._tcp.local" },
                    { "instanceName", "kitchen" }
                },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var candidate = new DiscoveredCandidate(
            Type: "mdns",
            Identifier: "living-room._esphomelib._tcp.local",
            SuggestedPluginTypeId: null,
            Metadata: new Dictionary<string, object?>
            {
                { "serviceType", "_esphomelib._tcp.local" },
                { "instanceName", "living-room" }
            });

        var result = index.Match(candidate);

        result.Should().BeNull();
    }

    [Fact]
    public void Index_groups_matchers_by_type_efficiently()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher(
                PluginTypeId: "p1",
                Type: "mdns",
                Criteria: new Dictionary<string, string> { { "serviceType", "_esphomelib._tcp.local" } },
                Prefill: null),
            new DiscoveryMatcher(
                PluginTypeId: "p2",
                Type: "ssdp",
                Criteria: new Dictionary<string, string> { { "deviceType", "upnp:rootdevice" } },
                Prefill: null),
            new DiscoveryMatcher(
                PluginTypeId: "p3",
                Type: "mdns",
                Criteria: new Dictionary<string, string> { { "serviceType", "_hap._tcp.local" } },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var byType = index.ByType;

        byType.Should().HaveCount(2);
        byType["mdns"].Should().HaveCount(2);
        byType["ssdp"].Should().HaveCount(1);
    }

    [Fact]
    public void Index_built_immutably_and_not_mutated()
    {
        var matchers = new[]
        {
            new DiscoveryMatcher(
                PluginTypeId: "p1",
                Type: "mdns",
                Criteria: new Dictionary<string, string> { { "serviceType", "_esphomelib._tcp.local" } },
                Prefill: null),
        };
        var index = new DiscoveryMatcherIndex(matchers);

        var byType1 = index.ByType;
        var byType2 = index.ByType;

        byType1.Should().BeSameAs(byType2);
    }
}
