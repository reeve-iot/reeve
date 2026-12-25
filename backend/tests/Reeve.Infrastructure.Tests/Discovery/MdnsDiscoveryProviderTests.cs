using System.Net;
using AwesomeAssertions;
using Makaretu.Dns;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Discovery.Mdns;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class MdnsDiscoveryProviderTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static readonly IOptions<DiscoveryOptions> ScanOptions = Options.Create(new DiscoveryOptions
    {
        IntervalSeconds = 5,
        CandidateTtlMinutes = 60,
        MaxCandidates = 1000,
        Mdns = new MdnsDiscoveryOptions
        {
            ServiceTypes = new[]
            {
                "_esphomelib._tcp.local",
                "_hap._tcp.local",
                "_googlecast._tcp.local",
                "_workstation._tcp.local"
            }
        }
    });

    private readonly FakeTimeProvider time = new();
    private readonly Queue<ScriptedTransport> transports = new();
    private readonly MdnsDiscoveryProvider provider;

    public MdnsDiscoveryProviderTests()
    {
        provider = Provider(ScanOptions);
    }

    [Fact]
    public async Task A_scan_also_looks_for_the_service_types_that_plugins_match_and_asks_for_each_once()
    {
        var transport = new ScriptedTransport([], serviceTypes: 5);
        transports.Enqueue(transport);
        var scanning = Provider(
            ScanOptions,
            Matcher("wled", "mdns", ("serviceType", "_wled._tcp.local")),
            Matcher("cast", "MDNS", ("ServiceType", "_GoogleCast._tcp")),
            Matcher("television", "ssdp", ("serviceType", "urn:example:service:television:1")));

        await ScanAsync(scanning, transport);

        transport.Asked.Should().Equal("_esphomelib._tcp", "_hap._tcp", "_googlecast._tcp", "_workstation._tcp", "_wled._tcp");
    }

    [Fact]
    public async Task A_setting_without_service_types_looks_for_none_of_a_plugin_either()
    {
        var transport = new ScriptedTransport([], serviceTypes: 1);
        transports.Enqueue(transport);
        var none = Options.Create(new DiscoveryOptions { Mdns = new MdnsDiscoveryOptions { ServiceTypes = [] } });
        var scan = Provider(none, Matcher("wled", "mdns", ("serviceType", "_wled._tcp.local"))).DiscoverAsync(CancellationToken.None);
        await transport.Started.WaitAsync(Bound);

        time.Advance(MdnsDiscoveryProvider.ScanBudget);
        await scan.WaitAsync(Bound);
        await transport.Disposed.WaitAsync(Bound);

        transport.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task The_address_of_a_candidate_is_its_IPv4_address()
    {
        var both = Announce("Lamp", "lamp.local", 8080, "192.168.1.10");
        both.AdditionalRecords.Add(new AAAARecord { Name = "lamp.local", Address = IPAddress.Parse("2001:db8::10") });
        var onlyV6 = new Message();
        onlyV6.Answers.Add(new SRVRecord { Name = "Kettle._hap._tcp.local", Target = "kettle.local", Port = 80 });
        onlyV6.AdditionalRecords.Add(new AAAARecord { Name = "kettle.local", Address = IPAddress.Parse("2001:db8::11") });

        var candidates = await ScanAsync(Script(both, onlyV6));

        candidates.Single(c => c.Identifier == "Lamp._hap._tcp.local").Metadata["address"].Should().Be("192.168.1.10");
        candidates.Single(c => c.Identifier == "Kettle._hap._tcp.local").Metadata.Should().NotContainKey("address");
    }

    [Fact]
    public async Task DiscoverAsync_cancellation_token_honored()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var exception = await Assert.ThrowsAsync<System.Threading.Tasks.TaskCanceledException>(
            async () => await provider.DiscoverAsync(cts.Token));
        exception.Should().NotBeNull();
    }

    [Fact]
    public async Task DiscoverAsync_completes_within_timeout()
    {
        var transport = Script(Announce("Lamp", "lamp.local", 8080, "192.168.1.10"));

        var scan = provider.DiscoverAsync(CancellationToken.None);
        await transport.Answered.WaitAsync(Bound);

        time.Advance(MdnsDiscoveryProvider.ScanBudget - TimeSpan.FromMilliseconds(1));
        scan.IsCompleted.Should().BeFalse("the scan keeps listening until its budget is spent");

        time.Advance(TimeSpan.FromMilliseconds(1));
        var candidates = await scan.WaitAsync(MdnsDiscoveryProvider.ScanBudget / 2);

        candidates.Should().ContainSingle(c => c.Identifier == "Lamp._hap._tcp.local",
            "what was heard before the budget expired is returned");
        await transport.Disposed.WaitAsync(Bound);
        transport.Stopped.Should().BeTrue("the multicast socket is released once the budget expires");
    }

    [Fact]
    public async Task DiscoverAsync_does_not_include_raw_txt_records()
    {
        var announce = Announce("Lamp", "lamp.local", 8080, "192.168.1.10");
        announce.AdditionalRecords.Add(new TXTRecord
        {
            Name = "Lamp._hap._tcp.local",
            Strings = ["serial=SN-SECRET-4711", "owner=alice@example.org"]
        });

        var candidates = await ScanAsync(Script(announce));

        var candidate = candidates.Should().ContainSingle().Subject;
        var rendered = string.Join("|", candidate.Metadata.Values.Select(Render));
        rendered.Should().NotContain("SN-SECRET-4711").And.NotContain("alice@example.org");
        candidate.Metadata.Keys.Should().NotContain(k => k.Equals("txt", StringComparison.OrdinalIgnoreCase) || k.Equals("rawTxt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DiscoverAsync_returns_read_only_collection()
    {
        var candidates = await ScanAsync(Script(Announce("Lamp", "lamp.local", 8080, "192.168.1.10")));

        candidates.Should().HaveCount(1);
        var asCollection = (ICollection<DiscoveredCandidate>)candidates;
        var add = () => asCollection.Add(candidates[0]);
        add.Should().Throw<NotSupportedException>("a caller cannot change the scan's result");
    }

    [Fact]
    public async Task DiscoverAsync_candidates_have_stable_identifiers()
    {
        var first = await ScanAsync(Script(Announce("Lamp", "lamp.local", 8080, "192.168.1.10")));
        var second = await ScanAsync(Script(Announce("Lamp", "lamp.local", 8080, "192.168.1.77")));

        first.Single().Metadata["addresses"].Should().BeEquivalentTo(new[] { "192.168.1.10" });
        second.Single().Metadata["addresses"].Should().BeEquivalentTo(new[] { "192.168.1.77" });
        second.Single().Identifier.Should().Be(first.Single().Identifier).And.Be("Lamp._hap._tcp.local");
    }

    [Fact]
    public async Task DiscoverAsync_metadata_includes_only_safe_fields()
    {
        var announce = Announce("Lamp", "lamp.local", 8080, "192.168.1.10");
        announce.AdditionalRecords.Add(new TXTRecord { Name = "Lamp._hap._tcp.local", Strings = ["id=AA:BB:CC:DD:EE:FF"] });

        var candidates = await ScanAsync(Script(announce));

        var metadata = candidates.Should().ContainSingle().Subject.Metadata;
        metadata.Keys.Should().BeEquivalentTo("host", "port", "addresses", "address", "instanceName", "serviceType");
        metadata["host"].Should().Be("lamp.local");
        metadata["port"].Should().Be(8080);
        metadata["instanceName"].Should().Be("Lamp");
        metadata["serviceType"].Should().Be("_hap._tcp.local");
    }

    [Fact]
    public async Task DiscoverAsync_dedup_by_identifier_within_scan()
    {
        var repeat = new Message();
        repeat.Answers.Add(new SRVRecord { Name = "lamp._HAP._tcp.local", Target = "lamp.local", Port = 8081 });

        var candidates = await ScanAsync(Script(
            Announce("Lamp", "lamp.local", 8080, "192.168.1.10"),
            repeat,
            Announce("Kettle", "kettle.local", 80, "192.168.1.11")));

        candidates.Select(c => c.Identifier).Should().BeEquivalentTo("Lamp._hap._tcp.local", "Kettle._hap._tcp.local");
        candidates.Single(c => c.Identifier == "Lamp._hap._tcp.local").Metadata["port"].Should().Be(8081,
            "a later answer for the same instance updates it instead of adding another candidate");
    }

    private ScriptedTransport Script(params Message[] answers)
    {
        var transport = new ScriptedTransport(answers, ScanOptions.Value.Mdns.ServiceTypes.Length);
        lock (transports)
        {
            transports.Enqueue(transport);
        }

        return transport;
    }

    private MdnsDiscoveryProvider Provider(IOptions<DiscoveryOptions> options, params DiscoveryMatcher[] matchers) =>
        new(
            options,
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex(matchers)),
            NullLogger<MdnsDiscoveryProvider>.Instance,
            time,
            () =>
            {
                lock (transports)
                {
                    return transports.Dequeue();
                }
            });

    private static DiscoveryMatcher Matcher(string pluginTypeId, string type, (string Key, string Value) criterion) =>
        new(pluginTypeId, type, new Dictionary<string, string> { [criterion.Key] = criterion.Value }, Prefill: null);

    private Task<IReadOnlyList<DiscoveredCandidate>> ScanAsync(ScriptedTransport transport) => ScanAsync(provider, transport);

    private async Task<IReadOnlyList<DiscoveredCandidate>> ScanAsync(MdnsDiscoveryProvider scanning, ScriptedTransport transport)
    {
        var scan = scanning.DiscoverAsync(CancellationToken.None);
        await transport.Answered.WaitAsync(Bound);
        time.Advance(MdnsDiscoveryProvider.ScanBudget);
        return await scan.WaitAsync(Bound);
    }

    private static Message Announce(string instance, string host, ushort port, string address)
    {
        var fqdn = $"{instance}._hap._tcp.local";
        var message = new Message();
        message.Answers.Add(new PTRRecord { Name = "_hap._tcp.local", DomainName = fqdn });
        message.Answers.Add(new SRVRecord { Name = fqdn, Target = host, Port = port });
        message.AdditionalRecords.Add(new ARecord { Name = host, Address = IPAddress.Parse(address) });
        return message;
    }

    private static string Render(object? value) =>
        value is System.Collections.IEnumerable items and not string
            ? string.Join(",", items.Cast<object?>())
            : value?.ToString() ?? string.Empty;

    private sealed class ScriptedTransport(IReadOnlyList<Message> answers, int serviceTypes)
        : MdnsDiscoveryProvider.IMdnsScanTransport
    {
        private readonly TaskCompletionSource answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> asked = [];

        public event Action<Message>? AnswerReceived;

        public IReadOnlyList<string> Asked => asked;

        public Task Started => started.Task;

        public Task Answered => answered.Task;

        public Task Disposed => disposed.Task;

        public bool Stopped { get; private set; }

        public void Start() => started.TrySetResult();

        public void QueryServiceInstances(string serviceType)
        {
            asked.Add(serviceType);
            if (asked.Count < serviceTypes)
            {
                return;
            }

            foreach (var answer in answers)
            {
                AnswerReceived?.Invoke(answer);
            }

            answered.TrySetResult();
        }

        public void Stop() => Stopped = true;

        public void Dispose() => disposed.TrySetResult();
    }
}
