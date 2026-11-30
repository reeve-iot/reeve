using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Secrets;
using Reeve.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Auditing;
using Reeve.Application.Auditing;
using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class SecretReferenceRefreshServiceTests
{
    private sealed class Network : IAsyncDisposable
    {
        public readonly List<Replica> Replicas = [];
        public readonly ConcurrentQueue<(string Channel, string From)> Published = new();

        public async ValueTask DisposeAsync()
        {
            foreach (var replica in Replicas) await replica.StopOwnerAsync();
        }
    }

    private sealed class FakeBus(Network network, string replicaId) : IClusterBus
    {
        private readonly Dictionary<string, List<Func<object, CancellationToken, Task>>> handlers = [];
        private readonly List<Func<CancellationToken, Task>> reconcilers = [];

        public async Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
        {
            network.Published.Enqueue((channel, replicaId));
            foreach (var other in network.Replicas.Where(replica => replica.Id != replicaId))
                foreach (var handler in other.Bus.HandlersFor(channel))
                    await handler(payload!, cancellationToken);
        }

        public Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IDisposable Subscribe<T>(string channel, Func<T, CancellationToken, Task> handler,
            Func<CancellationToken, Task>? onReconcile = null)
        {
            if (!handlers.TryGetValue(channel, out var list)) handlers[channel] = list = [];
            list.Add((payload, ct) => handler((T)payload, ct));
            if (onReconcile is not null) reconcilers.Add(onReconcile);
            return Substitute.For<IDisposable>();
        }

        public async Task ReconnectAsync()
        {
            foreach (var reconcile in reconcilers) await reconcile(CancellationToken.None);
        }

        public IReadOnlyList<Func<object, CancellationToken, Task>> HandlersFor(string channel) =>
            handlers.TryGetValue(channel, out var list) ? list : [];
    }

    private sealed class FakeProvider : ISecretResolver
    {
        public readonly Dictionary<string, string> Values = [];
        public readonly List<string> Reads = [];
        public readonly HashSet<string> Broken = new(StringComparer.Ordinal);
        public bool Down { get; set; }

        public Task<SecretValue> ResolveAsync(string reference, CancellationToken cancellationToken = default)
        {
            Reads.Add(reference);
            if (Down || Broken.Contains(reference)) throw new SecretProviderException(SecretProviderFailureKind.Unavailable, "down");
            return Task.FromResult(new SecretValue(Values[reference]));
        }

        public Task<SecretValue> ResolveUncachedAsync(string reference, CancellationToken cancellationToken = default) =>
            ResolveAsync(reference, cancellationToken);
    }

    private sealed class FakeHost(IReadOnlySet<string> initiallyReferenced) : ISecretRefreshHost
    {
        private volatile IReadOnlySet<string> referenced = initiallyReferenced;
        public IReadOnlySet<string> Referenced { get => referenced; set => referenced = value; }
        public void ResetScans() => Volatile.Write(ref scans, 0);
        private int scans;
        public int Scans => Volatile.Read(ref scans);
        public readonly List<string> Restarts = [];
        public Exception? FailNextRestart { get; set; }
        public Func<Task>? OnScan { get; set; }
        public Task? HoldFirstRestart { get; set; }

        public async Task<IReadOnlySet<string>> GetReferencedSecretsAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref scans);
            if (OnScan is { } onScan) await onScan();
            return referenced;
        }

        public readonly List<string> SettingReferences = [];

        public Task<IReadOnlyList<SecretReferenceOccurrence>> GetSecretReferenceOccurrencesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SecretReferenceOccurrence>>(referenced.Select(reference =>
                new SecretReferenceOccurrence(reference, "plugin-instance", "instance", "password"))
                .Concat(SettingReferences.Select(reference => new SecretReferenceOccurrence(reference, "setting", "deployment", "Database:Password")))
                .ToArray());

        public async Task RestartInstancesUsingAsync(IReadOnlySet<string> references, CancellationToken cancellationToken)
        {
            if (FailNextRestart is { } failure)
            {
                FailNextRestart = null;
                throw failure;
            }
            Restarts.Add(string.Join(',', references.Order(StringComparer.Ordinal)));
            if (HoldFirstRestart is { } hold)
            {
                HoldFirstRestart = null;
                await hold;
            }
        }

    }

    private sealed class Replica
    {
        public required string Id { get; init; }
        public required FakeBus Bus { get; init; }
        public required FakeProvider Provider { get; init; }
        public required FakeHost Host { get; init; }
        public required CachedSecretResolver Cache { get; init; }
        public required SecretReferenceRefreshService Service { get; init; }
        public required SecretDiagnosticsSnapshot Diagnostics { get; init; }
        public TestOwnedContext? Tenure { get; set; }
        public CancellationTokenSource? Stop { get; set; }
        public Task? Run { get; set; }

        public async Task StopOwnerAsync()
        {
            if (Stop is null || Run is null) return;
            await Stop.CancelAsync();
            await Run.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private static Replica AddReplica(Network network, string id, bool owner, params string[] referenced) =>
        AddReplica(network, id, owner, TimeProvider.System, new NullSecretResolutionFailureAuditor(), referenced);

    private static Replica AddReplica(Network network, string id, bool owner, TimeProvider time, params string[] referenced) =>
        AddReplica(network, id, owner, time, new NullSecretResolutionFailureAuditor(), referenced);

    private static Replica AddReplica(Network network, string id, bool owner, TimeProvider time,
        ISecretResolutionFailureAuditor failureAuditor, params string[] referenced)
    {
        var provider = new FakeProvider();
        var bus = new FakeBus(network, id);
        var host = new FakeHost(referenced.ToHashSet(StringComparer.Ordinal));
        var cache = new CachedSecretResolver(provider, new KnownSecretRegistry(), failureAuditor);
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(id);
        var options = Substitute.For<IOptionsMonitor<SecretReferenceOptions>>();
        options.CurrentValue.Returns(new SecretReferenceOptions { RefreshIntervalSeconds = 30 });
        var diagnostics = new SecretDiagnosticsSnapshot();
        var service = new SecretReferenceRefreshService(cache, bus, host, options,
            NullLogger<SecretReferenceRefreshService>.Instance, identity, time, diagnostics);
        var replica = new Replica { Id = id, Bus = bus, Provider = provider, Host = host, Cache = cache, Service = service, Diagnostics = diagnostics };
        if (owner) StartOwner(replica, network, settle: true);
        network.Replicas.Add(replica);
        return replica;
    }

    private static void StartOwner(Replica replica, Network network, bool settle)
    {
        var referenced = replica.Host.Referenced;
        if (settle) replica.Host.Referenced = new HashSet<string>();
        replica.Tenure = new TestOwnedContext(SecretReferenceRefreshService.Key);
        replica.Stop = new CancellationTokenSource();
        replica.Run = replica.Service.RunAsync(replica.Tenure, replica.Stop.Token);
        if (!settle) return;
        SpinWait.SpinUntil(() => network.Published.Any(entry => entry.Channel == ClusterChannels.SecretRefreshCandidates && entry.From == replica.Id),
            TimeSpan.FromSeconds(30)).Should().BeTrue("the pass at the start of the tenure ends before the test begins");
        replica.Host.Referenced = referenced;
        replica.Host.ResetScans();
        network.Published.Clear();
    }

    private static Task UntilAsync(Func<bool> condition, string because) => CountingTime.UntilAsync(condition, because);

    private static async Task HoldAsync(Replica replica, string reference, string value)
    {
        replica.Provider.Values[reference] = value;
        await replica.Cache.ResolveAsync(reference);
        replica.Provider.Reads.Clear();
    }

    [Fact]
    public async Task A_rotation_costs_the_owner_one_read_per_referenced_secret_and_each_holding_peer_one_read()
    {
        await using var network = new Network();
        var owner = AddReplica(network, "owner", true, "vault:a#k", "vault:b#k");
        var peerHolding = AddReplica(network, "peer-1", false, "vault:a#k", "vault:b#k");
        var peerNotHolding = AddReplica(network, "peer-2", false, "vault:a#k", "vault:b#k");
        await HoldAsync(owner, "vault:a#k", "old");
        await HoldAsync(owner, "vault:b#k", "stable");
        await HoldAsync(peerHolding, "vault:a#k", "old");
        foreach (var replica in network.Replicas) replica.Provider.Values["vault:b#k"] = "stable";
        foreach (var replica in network.Replicas) replica.Provider.Values["vault:a#k"] = "new";

        await peerNotHolding.Service.RefreshAcrossClusterAsync();
        await UntilAsync(() => peerNotHolding.Host.Scans == 1, "the owner's candidates reached the last peer");

        owner.Provider.Reads.Should().BeEquivalentTo("vault:a#k", "vault:b#k");
        peerHolding.Provider.Reads.Should().Equal("vault:a#k");
        peerNotHolding.Provider.Reads.Should().BeEmpty("a peer reads only the candidates it already holds");
        owner.Host.Restarts.Should().Equal("vault:a#k");
        peerHolding.Host.Restarts.Should().Equal("vault:a#k");
        peerNotHolding.Host.Restarts.Should().BeEmpty();
        owner.Cache.TryGetCachedValue("vault:a#k", out var served).Should().BeTrue();
        served.Value.Should().Be("new");
    }

    [Fact]
    public async Task The_owners_refresh_scan_publishes_how_many_references_do_not_resolve_and_a_later_scan_replaces_it()
    {
        await using var network = new Network();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-09T08:00:00Z"));
        var owner = AddReplica(network, "owner", true, clock, "vault:a#k", "vault:b#k");
        owner.Provider.Values["vault:a#k"] = "a";
        owner.Provider.Values["vault:b#k"] = "b";
        owner.Provider.Down = true;

        await owner.Service.RefreshAcrossClusterAsync();

        owner.Diagnostics.UnresolvedReferenceCount.Should().Be(2);
        var firstScan = owner.Diagnostics.UnresolvedReferencesAsOf;
        firstScan.Should().NotBeNull();

        owner.Provider.Down = false;
        clock.Advance(TimeSpan.FromSeconds(30));
        await owner.Service.RefreshAcrossClusterAsync();

        owner.Diagnostics.UnresolvedReferenceCount.Should().Be(0);
        owner.Diagnostics.UnresolvedReferencesAsOf.Should().BeAfter(firstScan!.Value);
    }

    [Fact]
    public async Task The_refresh_scan_counts_a_broken_deployment_setting_reference_as_the_startup_scan_does()
    {
        await using var network = new Network();
        var node = AddReplica(network, "node", true, "vault:a#k");
        node.Provider.Values["vault:a#k"] = "a";
        node.Host.SettingReferences.Add("vault:setting#k");
        node.Provider.Broken.Add("vault:setting#k");

        await node.Service.RefreshAcrossClusterAsync();

        node.Diagnostics.UnresolvedReferenceCount.Should().Be(1);
        node.Cache.TryGetCachedValue("vault:setting#k", out _).Should().BeFalse("a startup setting never enters the shared cache");

        node.Provider.Broken.Clear();
        node.Provider.Values["vault:setting#k"] = "fixed";
        await node.Service.RefreshAcrossClusterAsync();

        node.Diagnostics.UnresolvedReferenceCount.Should().Be(0);
    }

    [Fact]
    public async Task A_peer_that_only_refreshes_what_it_holds_does_not_publish_a_reference_count()
    {
        await using var network = new Network();
        AddReplica(network, "owner", true, "vault:a#k");
        var peer = AddReplica(network, "peer-1", false, "vault:a#k");
        foreach (var replica in network.Replicas) replica.Provider.Values["vault:a#k"] = "v";

        await peer.Service.RefreshAcrossClusterAsync();
        await UntilAsync(() => peer.Host.Scans == 1, "the owner's candidates reached the peer");

        peer.Diagnostics.UnresolvedReferenceCount.Should().BeNull();
    }

    [Fact]
    public async Task A_refresh_requested_on_a_peer_reaches_the_owners_loop_and_is_run_by_the_owner_only()
    {
        await using var network = new Network();
        var owner = AddReplica(network, "owner", true, "vault:a#k");
        var peer = AddReplica(network, "peer-1", false, "vault:a#k");
        var other = AddReplica(network, "peer-2", false, "vault:a#k");
        foreach (var replica in network.Replicas) replica.Provider.Values["vault:a#k"] = "v";

        await peer.Service.RefreshAcrossClusterAsync();
        await UntilAsync(() => network.Published.Contains((ClusterChannels.SecretRefreshCandidates, "owner")), "the owner ran its pass");

        network.Published.Should().Contain((ClusterChannels.SecretRefreshRequested, "peer-1"));
        owner.Provider.Reads.Should().Equal("vault:a#k");
        other.Provider.Reads.Should().BeEmpty();
        peer.Provider.Reads.Should().BeEmpty();
        owner.Host.Scans.Should().Be(1);
    }

    [Fact]
    public async Task A_request_message_on_a_replica_that_does_not_own_the_kind_does_nothing()
    {
        await using var network = new Network();
        await using var witnessNetwork = new Network();
        var peer = AddReplica(network, "peer-1", false, "vault:a#k");
        var owner = AddReplica(witnessNetwork, "owner", true, "vault:a#k");
        peer.Provider.Values["vault:a#k"] = "v";
        owner.Provider.Values["vault:a#k"] = "v";

        await peer.Bus.HandlersFor(ClusterChannels.SecretRefreshRequested).Single()(new ClusterSignal(), CancellationToken.None);
        await owner.Bus.HandlersFor(ClusterChannels.SecretRefreshRequested).Single()(new ClusterSignal(), CancellationToken.None);
        await UntilAsync(() => witnessNetwork.Published.Contains((ClusterChannels.SecretRefreshCandidates, "owner")), "the owner ran its pass");

        peer.Host.Scans.Should().Be(0);
        peer.Provider.Reads.Should().BeEmpty();
        network.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_message_on_the_owner_wakes_its_loop_without_running_the_pass_on_the_bus_thread()
    {
        await using var network = new Network();
        var owner = AddReplica(network, "owner", true, "vault:a#k");
        owner.Provider.Values["vault:a#k"] = "v";

        await owner.Bus.HandlersFor(ClusterChannels.SecretRefreshRequested).Single()(new ClusterSignal(), CancellationToken.None);
        await UntilAsync(() => owner.Provider.Reads.Count == 1, "the loop ran the requested pass");

        owner.Provider.Reads.Should().Equal("vault:a#k");
        owner.Host.Scans.Should().Be(1);
    }

    [Fact]
    public async Task A_refresh_requested_on_the_owner_runs_in_its_loop_under_the_tenure()
    {
        await using var network = new Network();
        var owner = AddReplica(network, "owner", true, "vault:a#k");
        owner.Provider.Values["vault:a#k"] = "v";

        var applied = await owner.Service.RefreshAcrossClusterAsync();

        applied.Should().BeTrue();
        owner.Provider.Reads.Should().Equal("vault:a#k");
        owner.Tenure!.Checks.Should().Be(1, "the owner asked its tenure before the one fetch");
    }

    [Fact]
    public async Task Disposing_the_service_during_a_running_pass_lets_the_pass_finish()
    {
        await using var network = new Network();
        var node = AddReplica(network, "only", true, "vault:a#k");
        node.Provider.Values["vault:a#k"] = "v";
        var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Host.OnScan = () => { scanning.TrySetResult(); return finishScan.Task; };

        var pass = node.Service.RefreshAcrossClusterAsync();
        await scanning.Task;
        node.Service.Dispose();
        finishScan.SetResult();

        (await pass.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
    }

    [Fact]
    public async Task A_single_owner_reads_each_secret_once_and_restarts_a_rotated_instance()
    {
        await using var network = new Network();
        var node = AddReplica(network, "only", true, "vault:a#k");
        await HoldAsync(node, "vault:a#k", "old");
        node.Provider.Values["vault:a#k"] = "new";

        await node.Service.RefreshAcrossClusterAsync();

        node.Provider.Reads.Should().Equal("vault:a#k");
        node.Host.Restarts.Should().Equal("vault:a#k");
    }

    [Fact]
    public async Task A_cached_reference_no_instance_uses_any_more_is_dropped_by_the_owner_and_by_peers()
    {
        await using var network = new Network();
        var owner = AddReplica(network, "owner", true, "vault:a#k");
        var peer = AddReplica(network, "peer-1", false, "vault:a#k");
        foreach (var replica in network.Replicas)
        {
            await HoldAsync(replica, "vault:a#k", "v");
            await HoldAsync(replica, "vault:gone#k", "v");
        }
        owner.Provider.Values["vault:a#k"] = "v";

        await owner.Service.RefreshAcrossClusterAsync();

        owner.Cache.TryGetCachedValue("vault:gone#k", out _).Should().BeFalse();
        peer.Cache.TryGetCachedValue("vault:gone#k", out _).Should().BeFalse();
        peer.Cache.TryGetCachedValue("vault:a#k", out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_rotation_whose_restart_faulted_is_restarted_by_the_next_pass_even_though_the_cache_already_has_the_new_value()
    {
        await using var network = new Network();
        var node = AddReplica(network, "only", true, "vault:a#k");
        await HoldAsync(node, "vault:a#k", "old");
        node.Provider.Values["vault:a#k"] = "new";
        node.Host.FailNextRestart = new InvalidOperationException("fault between the cache write and the restart");

        await node.Service.RefreshAcrossClusterAsync();
        node.Host.Restarts.Should().BeEmpty();

        await node.Service.RefreshAcrossClusterAsync();
        await node.Service.RefreshAcrossClusterAsync();

        node.Host.Restarts.Should().ContainSingle("the pending rotation is restarted once, then forgotten")
            .Which.Should().Be("vault:a#k");
    }

    [Fact]
    public async Task A_provider_outage_keeps_the_last_value_audits_the_failure_and_restarts_nothing()
    {
        var audit = Substitute.For<IAuditWriteConfirmation>();
        audit.TryWriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        var services = new ServiceCollection();
        services.AddSingleton(audit);
        using var provider = services.BuildServiceProvider();
        var auditor = new SecretResolutionFailureAuditor(provider.GetRequiredService<IServiceScopeFactory>());
        await using var network = new Network();
        var node = AddReplica(network, "only", true, TimeProvider.System, auditor, "vault:a#k");
        await HoldAsync(node, "vault:a#k", "last");
        node.Provider.Down = true;

        await node.Service.RefreshAcrossClusterAsync();
        var deployResolver = new WorkloadParameterReferenceResolver(node.Cache);
        (await deployResolver.ResolveAsync("ref:vault:a#k")).Should().BeOfType<WorkloadReferenceResolution.Success>();
        await node.Service.RefreshAcrossClusterAsync();

        await audit.Received(1).TryWriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "secrets.resolve_failed"
            && System.Text.Json.JsonSerializer.Serialize(entry.Metadata).Contains("vault:a#k")), Arg.Any<CancellationToken>());
        node.Host.Restarts.Should().BeEmpty();
        node.Cache.TryGetCachedValue("vault:a#k", out var served).Should().BeTrue();
        served.Value.Should().Be("last");

        node.Provider.Down = false;
        await node.Service.RefreshAcrossClusterAsync();
        node.Provider.Down = true;
        await node.Service.RefreshAcrossClusterAsync();
        await audit.Received(2).TryWriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_explicit_refresh_that_arrives_during_a_pass_is_served_by_one_more_pass_after_it()
    {
        await using var network = new Network();
        var node = AddReplica(network, "only", true, "vault:a#k");
        node.Provider.Values["vault:a#k"] = "v";
        var release = new TaskCompletionSource();
        node.Host.OnScan = () =>
        {
            node.Host.OnScan = null;
            return release.Task;
        };

        var first = node.Service.RefreshAcrossClusterAsync();
        await UntilAsync(() => node.Host.Scans == 1, "the first pass is scanning");
        var second = node.Service.RefreshAcrossClusterAsync();
        node.Host.Scans.Should().Be(1, "the second request waits for the pass after the running one");
        second.IsCompleted.Should().BeFalse();
        release.SetResult();

        (await first.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        (await second.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        node.Host.Scans.Should().Be(2, "the later request is served by one more pass, not dropped");
    }

    [Fact]
    public async Task Requests_that_arrive_together_are_served_by_one_pass()
    {
        await using var network = new Network();
        var node = AddReplica(network, "only", true, "vault:a#k");
        node.Provider.Values["vault:a#k"] = "v";
        var release = new TaskCompletionSource();
        node.Host.OnScan = () =>
        {
            node.Host.OnScan = null;
            return release.Task;
        };
        var running = node.Service.RefreshAcrossClusterAsync();
        await UntilAsync(() => node.Host.Scans == 1, "the first pass is scanning");

        var queued = new[] { node.Service.RefreshAcrossClusterAsync(), node.Service.RefreshAcrossClusterAsync() };
        release.SetResult();
        await Task.WhenAll(queued.Append(running).Select(task => task.WaitAsync(TimeSpan.FromSeconds(30))));

        node.Host.Scans.Should().Be(2, "the two queued requests share the pass after the running one");
    }

    [Fact]
    public async Task A_request_waiting_when_the_tenure_ends_is_answered_false()
    {
        await using var network = new Network();
        var node = AddReplica(network, "only", true, "vault:a#k");
        node.Provider.Values["vault:a#k"] = "v";
        var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Host.OnScan = () => { scanning.TrySetResult(); return release.Task; };
        var running = node.Service.RefreshAcrossClusterAsync();
        await scanning.Task;
        var queued = node.Service.RefreshAcrossClusterAsync();

        await node.Stop!.CancelAsync();
        release.SetResult();

        (await running.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeFalse("the pass was cut short by the stop");
        (await queued.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeFalse("the next pass never started");
        node.Provider.Reads.Should().BeEmpty("no secret is fetched once the stop began");
    }

    [Fact]
    public async Task An_explicit_refresh_after_the_tenure_ended_asks_the_new_owner_and_reports_the_request_sent()
    {
        await using var network = new Network();
        var node = AddReplica(network, "was-owner", true, "vault:a#k");
        await node.StopOwnerAsync();

        var applied = await node.Service.RefreshAcrossClusterAsync();

        applied.Should().BeTrue();
        network.Published.Should().Contain((ClusterChannels.SecretRefreshRequested, "was-owner"));
        node.Provider.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_tenure_check_fetches_nothing_ends_the_loop_and_does_not_report_success()
    {
        await using var network = new Network();
        var node = AddReplica(network, "only", true, "vault:a#k");
        node.Provider.Values["vault:a#k"] = "v";
        node.Tenure!.Revoke();

        var applied = await node.Service.RefreshAcrossClusterAsync();

        applied.Should().BeFalse();
        node.Provider.Reads.Should().BeEmpty();
        await node.Run!.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task A_tenure_check_that_fails_part_way_stops_the_pass_before_the_next_fetch()
    {
        await using var network = new Network();
        var node = AddReplica(network, "only", true, "vault:a#k", "vault:b#k");
        node.Provider.Values["vault:a#k"] = "a";
        node.Provider.Values["vault:b#k"] = "b";
        node.Tenure!.OnCheck = check => { if (check == 2) throw new OwnershipLostException(); };

        var applied = await node.Service.RefreshAcrossClusterAsync();

        applied.Should().BeFalse();
        node.Provider.Reads.Should().Equal("vault:a#k");
        node.Tenure.Checks.Should().Be(2);
    }

    [Fact]
    public async Task A_refused_tenure_check_fetches_no_deployment_setting_reference()
    {
        await using var network = new Network();
        var node = AddReplica(network, "only", true, "vault:a#k");
        node.Provider.Values["vault:a#k"] = "a";
        node.Host.SettingReferences.Add("vault:setting#k");
        node.Provider.Values["vault:setting#k"] = "s";
        node.Tenure!.OnCheck = check => { if (check == 2) throw new OwnershipLostException(); };

        var applied = await node.Service.RefreshAcrossClusterAsync();

        applied.Should().BeFalse();
        node.Provider.Reads.Should().Equal("vault:a#k");
    }

    [Fact]
    public async Task Two_passes_at_once_on_one_replica_restart_a_rotation_once()
    {
        await using var network = new Network();
        var peer = AddReplica(network, "peer-1", false, "vault:a#k");
        await HoldAsync(peer, "vault:a#k", "old");
        peer.Provider.Values["vault:a#k"] = "new";
        var release = new TaskCompletionSource();
        peer.Host.HoldFirstRestart = release.Task;
        var deliver = peer.Bus.HandlersFor(ClusterChannels.SecretRefreshCandidates).Single();
        var candidates = new SecretRefreshCandidateMessage(["vault:a#k"], "leader");

        var first = deliver(candidates, CancellationToken.None);
        await deliver(candidates, CancellationToken.None);
        release.SetResult();
        await first;

        peer.Host.Restarts.Should().Equal(["vault:a#k"], "the second pass must not restart what the first is restarting");
    }

    [Fact]
    public async Task A_bus_reconnect_refreshes_the_local_cache_and_restarts_a_rotated_reference()
    {
        await using var network = new Network();
        var peer = AddReplica(network, "peer-1", false, "vault:a#k");
        await HoldAsync(peer, "vault:a#k", "old");
        peer.Provider.Values["vault:a#k"] = "new";

        await peer.Bus.ReconnectAsync();

        peer.Provider.Reads.Should().Equal("vault:a#k");
        peer.Host.Restarts.Should().Equal("vault:a#k");
    }

    [Fact]
    public async Task A_replica_that_takes_the_kind_runs_a_pass_at_once_without_a_request_or_a_tick()
    {
        await using var network = new Network();
        var time = new CountingTime();
        var replica = AddReplica(network, "new-owner", false, time, "vault:a#k");
        replica.Provider.Values["vault:a#k"] = "v";

        StartOwner(replica, network, settle: false);
        await UntilAsync(() => replica.Host.Scans == 1, "the new owner scanned at the start of its tenure");
        await UntilAsync(() => network.Published.Contains((ClusterChannels.SecretRefreshCandidates, "new-owner")), "the first pass finished");

        replica.Provider.Reads.Should().Equal("vault:a#k");
    }

    [Fact]
    public async Task An_interval_tick_runs_only_in_the_owners_loop()
    {
        await using var network = new Network();
        var time = new CountingTime();
        var peer = AddReplica(network, "peer-1", false, time, "vault:a#k");
        await HoldAsync(peer, "vault:a#k", "old");
        peer.Provider.Values["vault:a#k"] = "new";
        var owner = AddReplica(network, "owner", true, time, "vault:a#k");
        owner.Provider.Values["vault:a#k"] = "new";
        await UntilAsync(() => time.Timers >= 1, "the owner's loop is waiting for its tick");

        time.Advance(TimeSpan.FromSeconds(30));
        await UntilAsync(() => owner.Host.Scans == 1, "the owner's tick scanned the database");
        await UntilAsync(() => network.Published.Contains((ClusterChannels.SecretRefreshCandidates, "owner")), "the owner finished its pass");

        owner.Provider.Reads.Should().Equal("vault:a#k");
        network.Published.Select(entry => entry.From).Distinct().Should().Equal(["owner"], "a replica without the kind has no tick");
    }
}
