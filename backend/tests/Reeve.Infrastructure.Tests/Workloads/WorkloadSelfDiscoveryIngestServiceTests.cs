using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Discovery;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Discovery.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Domain;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadSelfDiscoveryIngestServiceTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private const string PluginTypeId = "acme.zwave";
    private const string WorkloadId = "controller";

    private readonly IWorkloadInstanceRepository repository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadReconcileInputsProvider inputsProvider = Substitute.For<IWorkloadReconcileInputsProvider>();
    private readonly RecordingSink sink = new();
    private readonly InMemoryInventoryStore store = new();

    private readonly RecordingDeploymentConsentStore consentStore = new();
    private readonly RecordingLogger<WorkloadSelfDiscoveryIngestService> logger = new();

    private WorkloadSelfDiscoveryIngestService CreateService() =>
        new(repository, inputsProvider, consentStore, sink, new HardwareInventoryIngestor(store, new FixedClock(Now)),
            logger);

    private sealed class RecordingSink : IWorkloadDiscoveryCandidateSink
    {
        public List<DiscoveryCandidateEnvelope> Enqueued { get; } = new();

        public bool TryEnqueue(DiscoveryCandidateEnvelope envelope)
        {
            Enqueued.Add(envelope);
            return true;
        }
    }

    private sealed class InMemoryInventoryStore : INodeHardwareInventoryStore
    {
        private readonly List<NodeHardwareInventoryItem> _items = new();
        public IReadOnlyList<NodeHardwareInventoryItem> Items => _items;

        public Task<NodeHardwareInventoryItem?> FindAsync(string nodeName, string devicePath, CancellationToken ct) =>
            Task.FromResult(_items.FirstOrDefault(i => i.NodeName == nodeName && i.DevicePath == devicePath));

        public Task AddAsync(NodeHardwareInventoryItem item, CancellationToken ct)
        {
            _items.Add(item);
            return Task.CompletedTask;
        }

        public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetForNodeAsync(string nodeName, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(
                _items.Where(i => i.NodeName == nodeName).ToList());

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> FindByDevicePathAsync(string devicePath, CancellationToken ct) =>
            throw new NotSupportedException("The ingest path never reads by device path.");

        public Task<IReadOnlyList<NodeHardwareInventoryItem>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NodeHardwareInventoryItem>>(_items.ToList());
    }

    private sealed class FixedClock(DateTimeOffset now) : Reeve.Application.Abstractions.ISystemClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }

    private static WorkloadInstance Instance(WorkloadInstanceState state = WorkloadInstanceState.Healthy, Guid? id = null)
    {
        var instance = WorkloadInstance.Create(id ?? Guid.NewGuid(), Guid.NewGuid(), PluginTypeId, WorkloadId, Now);
        instance.SetProvider(KubernetesProvider.Id, Now);
        instance.SetDesiredSpecHash("spec-hash-abc", Now);

        if (state == WorkloadInstanceState.Terminating)
        {
            instance.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, Now);
        }
        else if (state != WorkloadInstanceState.PendingConfiguration)
        {
            instance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, Now);
            if (state == WorkloadInstanceState.Healthy)
            {
                instance.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, Now);
            }
        }

        return instance;
    }

    private static readonly string[] ScannerHostPaths = ["/sys/bus/usb", "/dev/serial", "/dev/dri"];

    private WorkloadReconcileInputsResult Inputs(
        bool callsBackendRest, WorkloadKind kind = WorkloadKind.SingleNode, IReadOnlyCollection<string>? hostPaths = null)
    {
        consentStore.SeedEffectiveGrant(PluginTypeId, new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            [WorkloadId] = new()
            {
                Kind = kind,
                CallsBackendRest = callsBackendRest,
                HostPaths = new HashSet<string>(hostPaths ?? [], StringComparer.Ordinal),
            },
        });
        return WorkloadReconcileInputsResult.Declared(Build(kind));
    }

    private static WorkloadReconcileInputs Build(WorkloadKind kind) => new()
    {
        WorkloadManifest = new WorkloadManifest
        {
            Id = WorkloadId,
            DisplayName = "Z-Wave",
            Image = new WorkloadImage { Ref = "ghcr.io/reeve-iot/zwave", Digest = "sha256:" + new string('a', 64) },
            Kind = kind,
            Health = new WorkloadHealth { Mode = new WorkloadHealthMode("adapter-session"), HeartbeatSeconds = 30 },
            Parameters = Array.Empty<WorkloadParameter>(),
        },
        ResolvedParameters = new Dictionary<string, string?>(),
        Settings = new WorkloadOrchestratorSettings(),
        EffectiveProvider = KubernetesProvider.Descriptor,
        Namer = DefaultWorkloadResourceNamer.Instance,
        InstalledGroupVersion = "1.2.3",
        Bootstrap = new WorkloadBootstrapContext
            {
                InstanceId = Guid.NewGuid(),
                SecretName = "reeve-wl-secret",
                AppVersion = "1.2.3",
                Values = ReeveBootstrapValueProvider.Resolve(new ReeveBootstrapInputs { InstanceId = Guid.NewGuid(), GatewayBaseUrl = "ws://reeve-backend.reeve.svc.cluster.local", BackendBaseUrl = "ws://reeve-backend.reeve.svc.cluster.local" }),
            },
    };

    private static DiscoveryCandidateEnvelope Candidate(string identifier = "usb:1234:5678:serial") => new(
        Type: "usb", Identifier: identifier,
        Metadata: new Dictionary<string, object?> { ["vendor"] = "1234" }, ObservedAtUtc: Now);

    private static HardwareInventoryEnvelope InventoryEnv(string path = "/dev/serial/by-id/usb-adapter-A") => new(
        NodeName: "node-1", DeviceKind: "usb-serial", DevicePath: path, Label: "CP2102",
        Attributes: new Dictionary<string, object?> { ["vendor"] = "10c4" }, ObservedAtUtc: Now);

    private void ArrangeConsented(
        WorkloadInstance instance, bool callsBackendRest, WorkloadKind kind = WorkloadKind.SingleNode,
        IReadOnlyCollection<string>? hostPaths = null)
    {
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        inputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(Inputs(callsBackendRest, kind, hostPaths));
    }

    [Fact]
    public async Task Consented_instance_enqueues_candidates_to_the_sink()
    {
        var instance = Instance();
        ArrangeConsented(instance, callsBackendRest: true);
        var batch = new List<DiscoveryCandidateEnvelope> { Candidate("usb:a"), Candidate("usb:b") };

        var outcome = await CreateService().IngestCandidatesAsync(instance.Id, batch, CancellationToken.None);

        outcome.Should().Be(WorkloadSelfIngestOutcome.Success);
        sink.Enqueued.Select(e => e.Identifier).Should().BeEquivalentTo(new[] { "usb:a", "usb:b" });
    }

    [Fact]
    public async Task Consented_instance_ingests_inventory_inside_its_consented_host_paths_into_the_store()
    {
        var instance = Instance();
        ArrangeConsented(instance, callsBackendRest: true, hostPaths: ScannerHostPaths);
        var batch = new List<HardwareInventoryEnvelope>
        {
            InventoryEnv("/dev/serial/by-id/usb-adapter-A"), InventoryEnv("/dev/dri/renderD128"),
        };

        var outcome = await CreateService().IngestInventoryAsync(instance.Id, batch, CancellationToken.None);

        outcome.Should().Be(WorkloadSelfIngestOutcome.Success);
        store.Items.Select(i => i.DevicePath).Should().BeEquivalentTo(new[] { "/dev/serial/by-id/usb-adapter-A", "/dev/dri/renderD128" });
        logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_workload_consented_to_call_the_backend_but_to_inspect_no_host_tree_writes_no_inventory()
    {
        var instance = Instance();
        ArrangeConsented(instance, callsBackendRest: true);
        var batch = new List<HardwareInventoryEnvelope> { InventoryEnv("/dev/serial/by-id/usb-adapter-A"), InventoryEnv("/dev/ttyUSB0") };

        var outcome = await CreateService().IngestInventoryAsync(instance.Id, batch, CancellationToken.None);

        outcome.Should().Be(WorkloadSelfIngestOutcome.Success, "a dropped member never fails the batch");
        store.Items.Should().BeEmpty();
        logger.Warnings.Should().ContainSingle().Which.Should()
            .Contain(instance.Id.ToString()).And.Contain("2");
    }

    [Theory]
    [InlineData("/dev/ttyUSB0")]
    [InlineData("/dev/serialx/by-id/usb-adapter-A")]
    [InlineData("/dev/serial/../ttyUSB0")]
    [InlineData("/dev/serial/./by-id/usb-adapter-A")]
    [InlineData("/dev/serial//by-id/usb-adapter-A")]
    [InlineData("/dev/dri/../../run/docker.sock")]
    public async Task A_device_path_outside_every_consented_host_path_is_dropped(string path)
    {
        var instance = Instance();
        ArrangeConsented(instance, callsBackendRest: true, kind: WorkloadKind.ScanPerNode, hostPaths: ScannerHostPaths);
        var batch = new List<HardwareInventoryEnvelope> { InventoryEnv(path), InventoryEnv("/dev/dri/renderD128") };

        var outcome = await CreateService().IngestInventoryAsync(instance.Id, batch, CancellationToken.None);

        outcome.Should().Be(WorkloadSelfIngestOutcome.Success);
        store.Items.Select(i => i.DevicePath).Should().Equal("/dev/dri/renderD128");
        logger.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task Non_consented_instance_returns_not_consented_and_ingests_nothing()
    {
        var instance = Instance();
        ArrangeConsented(instance, callsBackendRest: false);

        var candidateOutcome = await CreateService()
            .IngestCandidatesAsync(instance.Id, new List<DiscoveryCandidateEnvelope> { Candidate() }, CancellationToken.None);
        var inventoryOutcome = await CreateService()
            .IngestInventoryAsync(instance.Id, new List<HardwareInventoryEnvelope> { InventoryEnv() }, CancellationToken.None);

        candidateOutcome.Should().Be(WorkloadSelfIngestOutcome.NotConsented);
        inventoryOutcome.Should().Be(WorkloadSelfIngestOutcome.NotConsented);
        sink.Enqueued.Should().BeEmpty();
        store.Items.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_undeclared_or_refused_workload_is_treated_as_not_consented(bool refused)
    {
        var instance = Instance();
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        _ = Inputs(callsBackendRest: true);
        inputsProvider.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(refused
            ? WorkloadReconcileInputsResult.HostRefused("the host refused (test)")
            : WorkloadReconcileInputsResult.NotDeclared);

        var candidateOutcome = await CreateService()
            .IngestCandidatesAsync(instance.Id, new List<DiscoveryCandidateEnvelope> { Candidate() }, CancellationToken.None);
        var inventoryOutcome = await CreateService()
            .IngestInventoryAsync(instance.Id, new List<HardwareInventoryEnvelope> { InventoryEnv() }, CancellationToken.None);

        candidateOutcome.Should().Be(WorkloadSelfIngestOutcome.NotConsented);
        inventoryOutcome.Should().Be(WorkloadSelfIngestOutcome.NotConsented);
        sink.Enqueued.Should().BeEmpty();
        store.Items.Should().BeEmpty();
        if (refused)
        {
            logger.Warnings.Should().HaveCount(2).And.OnlyContain(message =>
                message.Contains("the host refused (test)") && message.Contains(instance.Id.ToString()));
        }
        else
        {
            logger.Warnings.Should().BeEmpty("a workload that is gone is nothing wrong");
        }
    }

    [Fact]
    public async Task Unknown_instance_returns_not_found_and_ingests_nothing()
    {
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((WorkloadInstance?)null);

        var candidateOutcome = await CreateService()
            .IngestCandidatesAsync(Guid.NewGuid(), new List<DiscoveryCandidateEnvelope> { Candidate() }, CancellationToken.None);
        var inventoryOutcome = await CreateService()
            .IngestInventoryAsync(Guid.NewGuid(), new List<HardwareInventoryEnvelope> { InventoryEnv() }, CancellationToken.None);

        candidateOutcome.Should().Be(WorkloadSelfIngestOutcome.NotFound);
        inventoryOutcome.Should().Be(WorkloadSelfIngestOutcome.NotFound);
        sink.Enqueued.Should().BeEmpty();
        store.Items.Should().BeEmpty();
        await inputsProvider.DidNotReceive().GetInputsAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Terminating_instance_returns_not_found_fail_closed_and_ingests_nothing()
    {
        var instance = Instance(WorkloadInstanceState.Terminating);
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);

        var outcome = await CreateService()
            .IngestInventoryAsync(instance.Id, new List<HardwareInventoryEnvelope> { InventoryEnv() }, CancellationToken.None);

        outcome.Should().Be(WorkloadSelfIngestOutcome.NotFound);
        store.Items.Should().BeEmpty();
        await inputsProvider.DidNotReceive().GetInputsAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Consented_scan_instance_ingests_candidates_and_inventory()
    {
        var instance = Instance();
        ArrangeConsented(instance, callsBackendRest: true, kind: WorkloadKind.ScanPerNode, hostPaths: ScannerHostPaths);

        var candidateOutcome = await CreateService().IngestCandidatesAsync(
            instance.Id, new List<DiscoveryCandidateEnvelope> { Candidate("usb:a"), Candidate("usb:b") }, CancellationToken.None);
        var inventoryOutcome = await CreateService().IngestInventoryAsync(
            instance.Id, new List<HardwareInventoryEnvelope> { InventoryEnv("/dev/serial/by-id/usb-adapter-A") }, CancellationToken.None);

        candidateOutcome.Should().Be(WorkloadSelfIngestOutcome.Success);
        inventoryOutcome.Should().Be(WorkloadSelfIngestOutcome.Success);
        sink.Enqueued.Select(e => e.Identifier).Should().BeEquivalentTo(new[] { "usb:a", "usb:b" });
        store.Items.Select(i => i.DevicePath).Should().BeEquivalentTo(new[] { "/dev/serial/by-id/usb-adapter-A" });
    }

    [Fact]
    public async Task Non_consented_scan_instance_returns_not_consented_and_ingests_nothing()
    {
        var instance = Instance();
        ArrangeConsented(instance, callsBackendRest: false, kind: WorkloadKind.ScanPerNode);

        var candidateOutcome = await CreateService()
            .IngestCandidatesAsync(instance.Id, new List<DiscoveryCandidateEnvelope> { Candidate() }, CancellationToken.None);
        var inventoryOutcome = await CreateService()
            .IngestInventoryAsync(instance.Id, new List<HardwareInventoryEnvelope> { InventoryEnv() }, CancellationToken.None);

        candidateOutcome.Should().Be(WorkloadSelfIngestOutcome.NotConsented);
        inventoryOutcome.Should().Be(WorkloadSelfIngestOutcome.NotConsented);
        sink.Enqueued.Should().BeEmpty();
        store.Items.Should().BeEmpty();
    }
}
