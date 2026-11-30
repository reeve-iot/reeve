using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class SessionDiscoveryCandidateProviderTests
{
    private static SessionDiscoveryCandidateProvider Build() =>
        new(new DiscoveryCandidateEnvelopeValidator(), NullLogger<SessionDiscoveryCandidateProvider>.Instance);

    private static DiscoveryCandidateEnvelope BleEnvelope(string identifier, IReadOnlyDictionary<string, object?>? metadata = null) =>
        new("ble", identifier, metadata ?? new Dictionary<string, object?>(), DateTimeOffset.UtcNow);

    [Fact]
    public async Task An_enqueued_candidate_is_drained_as_a_DiscoveredCandidate_on_the_next_scan()
    {
        var provider = Build();

        provider.TryEnqueue(BleEnvelope("AA:BB:CC:DD:EE:FF")).Should().BeTrue();
        var drained = await provider.DiscoverAsync(CancellationToken.None);

        drained.Should().ContainSingle();
        drained[0].Type.Should().Be("ble");
        drained[0].Identifier.Should().Be("AA:BB:CC:DD:EE:FF");
        drained[0].SuggestedPluginTypeId.Should().BeNull("the matcher index fills it later in DiscoveryService");
    }

    [Fact]
    public async Task Draining_twice_yields_the_candidate_only_once()
    {
        var provider = Build();
        provider.TryEnqueue(BleEnvelope("dev-1"));

        (await provider.DiscoverAsync(CancellationToken.None)).Should().ContainSingle();
        (await provider.DiscoverAsync(CancellationToken.None)).Should().BeEmpty("the channel was drained");
    }

    [Fact]
    public async Task Repeated_announcements_of_one_candidate_take_one_slot_and_keep_the_latest()
    {
        var provider = Build();
        for (var i = 0; i < 1500; i++)
        {
            provider.TryEnqueue(BleEnvelope("chatty", new Dictionary<string, object?> { ["rssi"] = i })).Should().BeTrue();
        }

        provider.TryEnqueue(BleEnvelope("quiet")).Should().BeTrue();
        var drained = await provider.DiscoverAsync(CancellationToken.None);

        drained.Select(c => c.Identifier).Should().BeEquivalentTo(["chatty", "quiet"]);
        drained.Single(c => c.Identifier == "chatty").Metadata["rssi"].Should().Be(1499);
    }

    [Fact]
    public async Task A_full_queue_refuses_a_new_candidate_keeps_the_waiting_ones_and_warns_at_the_next_scan()
    {
        var logger = new CapturingLogger();
        var provider = new SessionDiscoveryCandidateProvider(new DiscoveryCandidateEnvelopeValidator(), logger);
        for (var i = 0; i < 1000; i++)
        {
            provider.TryEnqueue(BleEnvelope($"dev-{i}")).Should().BeTrue();
        }

        provider.TryEnqueue(BleEnvelope("one-too-many")).Should().BeFalse();
        provider.TryEnqueue(BleEnvelope("dev-0")).Should().BeTrue("a waiting candidate is refreshed, not refused");
        var drained = await provider.DiscoverAsync(CancellationToken.None);

        drained.Should().HaveCount(1000).And.Contain(c => c.Identifier == "dev-0");
        logger.Warnings.Should().ContainSingle();
        provider.TryEnqueue(BleEnvelope("one-too-many")).Should().BeTrue("the scan drained the queue");
    }

    private sealed class CapturingLogger : ILogger<SessionDiscoveryCandidateProvider>
    {
        public List<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public void An_unknown_type_is_rejected_and_not_enqueued()
    {
        var provider = Build();
        var rejected = new DiscoveryCandidateEnvelope("notreal", "dev-x", new Dictionary<string, object?>(), DateTimeOffset.UtcNow);

        provider.TryEnqueue(rejected).Should().BeFalse();
    }

    [Fact]
    public void An_empty_identifier_is_rejected()
    {
        var provider = Build();
        provider.TryEnqueue(BleEnvelope("   ")).Should().BeFalse();
    }

    [Fact]
    public async Task Metadata_is_preserved_through_the_channel_to_the_drained_candidate()
    {
        var provider = Build();
        var metadata = new Dictionary<string, object?>
        {
            ["rssi"] = -71,
            ["name"] = "Flower care",
            ["manufacturerData"] = "AABBCC",
            ["serviceUUIDs"] = new[] { "0000fe95-0000-1000-8000-00805f9b34fb" },
        };
        provider.TryEnqueue(BleEnvelope("AA:BB:CC:DD:EE:FF", metadata)).Should().BeTrue();

        var drained = await provider.DiscoverAsync(CancellationToken.None);

        drained[0].Metadata.Should().ContainKeys("rssi", "name", "manufacturerData", "serviceUUIDs");
        drained[0].Metadata["rssi"].Should().Be(-71);
    }

    [Fact]
    public void ProviderType_is_the_stable_session_discriminator()
    {
        Build().ProviderType.Should().Be("workload-session");
    }
}
