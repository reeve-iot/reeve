using System.Net;
using AwesomeAssertions;
using Makaretu.Dns;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery.Mdns;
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
        provider = new MdnsDiscoveryProvider(ScanOptions, NullLogger<MdnsDiscoveryProvider>.Instance, time, () =>
        {
            lock (transports)
            {
                return transports.Dequeue();
            }
        });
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
        metadata.Keys.Should().BeEquivalentTo("host", "port", "addresses", "instanceName", "serviceType");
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

    private async Task<IReadOnlyList<DiscoveredCandidate>> ScanAsync(ScriptedTransport transport)
    {
        var scan = provider.DiscoverAsync(CancellationToken.None);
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
        private int queries;

        public event Action<Message>? AnswerReceived;

        public Task Answered => answered.Task;

        public Task Disposed => disposed.Task;

        public bool Stopped { get; private set; }

        public void Start()
        {
        }

        public void QueryServiceInstances(string serviceType)
        {
            if (++queries < serviceTypes)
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
