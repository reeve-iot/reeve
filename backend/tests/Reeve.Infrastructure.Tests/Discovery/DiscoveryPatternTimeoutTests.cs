using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DiscoveryPatternTimeoutTests
{
    private const string CatastrophicPattern = "^(a+)+$";

    private static readonly string HostileInput = new string('a', 64) + "!";

    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(1);

    private static DiscoveredCandidate Candidate(string type, string key, string value) =>
        new(type, "id", null, new Dictionary<string, object?> { [key] = value });

    private static IReadOnlyDictionary<string, string> Criteria(string key, string pattern) =>
        new Dictionary<string, string> { [key] = pattern };

    [Theory]
    [InlineData("ble", "name", "namePattern")]
    [InlineData("dhcp", "hostname", "hostnamePattern")]
    [InlineData("ssdp", "server", "serverPattern")]
    [InlineData("usb", "serial", "serialPattern")]
    public void A_pattern_that_times_out_counts_as_no_match_and_is_logged_with_the_plugin(string type, string metadataKey, string criterion)
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var patterns = new DiscoveryPatternMatcher(ShortTimeout, logger);
        var candidate = Candidate(type, metadataKey, HostileInput);
        var criteria = Criteria(criterion, CatastrophicPattern);

        var matched = type switch
        {
            "ble" => BleMatcher.Matches(candidate, criteria, patterns, "acme.plugin"),
            "dhcp" => DhcpMatcher.Matches(candidate, criteria, patterns, "acme.plugin"),
            "ssdp" => SsdpMatcher.Matches(candidate, criteria, patterns, "acme.plugin"),
            _ => UsbMatcher.Matches(candidate, criteria, patterns, "acme.plugin"),
        };

        matched.Should().BeFalse();
        logger.ReceivedCalls()
            .Select(call => call.GetArguments())
            .Should().Contain(arguments => (LogLevel)arguments[0]! == LogLevel.Warning && arguments[2]!.ToString()!.Contains("acme.plugin"));
    }

    [Fact]
    public void A_pattern_that_finishes_in_time_still_matches()
    {
        var patterns = new DiscoveryPatternMatcher(TimeSpan.FromSeconds(5), Substitute.For<ILogger>());

        BleMatcher.Matches(Candidate("ble", "name", "Sensor-1"), Criteria("namePattern", "^sensor-\\d$"), patterns, "acme.plugin")
            .Should().BeTrue();
    }

    [Fact]
    public void An_index_keeps_matching_other_plugins_after_a_pattern_times_out()
    {
        var logger = Substitute.For<ILogger>();
        var index = new DiscoveryMatcherIndex(
            [
                new DiscoveryMatcher("slow.plugin", "ble", Criteria("namePattern", CatastrophicPattern), null),
                new DiscoveryMatcher("fast.plugin", "ble", Criteria("namePattern", "!$"), null),
            ],
            logger);

        index.Match(Candidate("ble", "name", HostileInput)).Should().Be("fast.plugin");
    }

    [Fact]
    public void A_manifest_with_an_invalid_pattern_is_refused()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns("acme.plugin");
        factory.DisplayName.Returns("Acme");
        factory.DiscoveryMatchers.Returns([new PluginDiscoveryMatcher("ble", Criteria("namePattern", "(unclosed"))]);

        PluginManifestValidator.ValidateDeclared("acme.plugin", Describe(factory))
            .Should().Contain(error => error.Contains("namePattern"));
    }

    [Fact]
    public void A_manifest_with_a_valid_pattern_is_accepted()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns("acme.plugin");
        factory.DisplayName.Returns("Acme");
        factory.DiscoveryMatchers.Returns([new PluginDiscoveryMatcher("ble", Criteria("namePattern", "^sensor"))]);

        PluginManifestValidator.ValidateDeclared("acme.plugin", Describe(factory)).Should().BeEmpty();
    }

    private static PluginFactoryDescriptor Describe(IPluginFactory factory) => new(
        factory.DisplayName,
        factory.Description,
        factory.Category,
        [],
        [.. factory.DiscoveryMatchers],
        [],
        [],
        [],
        false);
}
