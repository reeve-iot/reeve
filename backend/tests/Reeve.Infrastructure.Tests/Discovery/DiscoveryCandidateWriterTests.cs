using AwesomeAssertions;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Discovery.Mdns;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DiscoveryCandidateWriterTests
{
    private readonly RecordingDiscoveryCandidates candidates = new();

    [Fact]
    public async Task The_same_device_twice_in_one_batch_is_one_sighting_with_what_was_heard_last()
    {
        (await WriteAsync(Candidate("a", "10.0.0.5"), Candidate("a", "10.0.0.9"))).Should().Be(1);

        candidates.Seen.Should().ContainSingle().Which.MetadataJson.Should().Contain("10.0.0.9");
    }

    [Fact]
    public async Task Equal_identifiers_of_two_types_are_two_devices()
    {
        (await WriteAsync(Candidate("a"), Candidate("a") with { Type = "other" })).Should().Be(2);

        candidates.Seen.Select(sighting => sighting.Type).Should().BeEquivalentTo("test", "other");
    }

    [Fact]
    public async Task A_write_that_saves_nothing_at_all_fails_and_names_the_reason()
    {
        candidates.Answer = sightings => new SightingsOutcome(sightings.Length, "the database is away");

        var write = () => WriteAsync(Candidate("a"), Candidate("b"));

        await write.Should().ThrowAsync<InvalidOperationException>().WithMessage("*2 discovered*the database is away");
    }

    [Fact]
    public async Task A_write_that_saves_some_devices_succeeds()
    {
        candidates.Answer = _ => new SightingsOutcome(1, "too long");

        (await WriteAsync(Candidate("a"), Candidate("b"))).Should().Be(2);
    }

    [Fact]
    public async Task Metadata_heard_in_a_different_order_is_the_same_metadata()
    {
        var addresses = Enumerable.Range(1, 80).Select(i => $"192.168.1.{i}").ToArray();
        await WriteAsync(MdnsCandidate(addresses));
        var first = candidates.Seen.Single().MetadataJson;

        await WriteAsync(MdnsCandidate(addresses.Reverse()));

        candidates.Seen.Single().MetadataJson.Should().Be(first);
    }

    private Task<int> WriteAsync(params DiscoveredCandidate[] found) =>
        new DiscoveryCandidateWriter(
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])), candidates.Cluster)
            .WriteAsync(found, CancellationToken.None);

    private static DiscoveredCandidate Candidate(string identifier, string host = "10.0.0.5") =>
        new("test", identifier, null, new Dictionary<string, object?> { ["host"] = host, ["port"] = 8080 });

    private static DiscoveredCandidate MdnsCandidate(IEnumerable<string> addresses)
    {
        var info = new MdnsDiscoveryProvider.MdnsServiceInfo { InstanceName = "lamp._hap._tcp.local", Host = "lamp.local", Port = 80 };
        foreach (var address in addresses)
        {
            info.Addresses.TryAdd(address, true);
        }

        var found = MdnsDiscoveryProvider.BuildCandidate(info);
        return found with { Metadata = found.Metadata.Reverse().ToDictionary(entry => entry.Key, entry => entry.Value) };
    }
}
