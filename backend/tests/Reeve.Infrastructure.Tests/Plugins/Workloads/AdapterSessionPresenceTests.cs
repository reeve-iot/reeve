using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class AdapterSessionPresenceTests
{
    private const string Group = "reeve.bt";
    private const string Version = "1.2.0";
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid PluginInstance = Guid.NewGuid();

    private readonly IWorkloadInstanceRepository _rows = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadGroupRepository _groups = Substitute.For<IWorkloadGroupRepository>();
    private readonly IWorkloadGroupManifestSource _manifests = Substitute.For<IWorkloadGroupManifestSource>();
    private readonly IWorkloadSessionRegistry _registry = Substitute.For<IWorkloadSessionRegistry>();
    private readonly AdapterSessionManifestMemo _memo = new();

    private AdapterSessionPresence Reader() =>
        new(_rows, _groups, _manifests, _registry, _memo, NullLogger<AdapterSessionPresence>.Instance);

    private static WorkloadInstance Row(string workloadId) =>
        WorkloadInstance.Create(Guid.NewGuid(), PluginInstance, Group, workloadId, Now);

    private static WorkloadManifest Workload(string id, WorkloadHealthMode mode) => new()
    {
        Id = id,
        DisplayName = id,
        Image = new WorkloadImage { Ref = "registry.example/x", Digest = "sha256:" + new string('a', 64) },
        Kind = WorkloadKind.SingleNode,
        Health = new WorkloadHealth { Mode = mode },
    };

    private static DeploymentManifest Manifest(params WorkloadManifest[] workloads) =>
        new() { SchemaVersion = 1, Workloads = workloads };

    private static readonly WorkloadHealthMode AdapterSession = new("adapter-session");

    private void Given(IReadOnlyList<WorkloadInstance> rows, DeploymentManifest? atVersion, bool refused = false, string? installedVersion = Version)
    {
        _rows.ListByPluginInstanceAsync(PluginInstance, Arg.Any<CancellationToken>()).Returns(Task.FromResult(rows));
        _manifests.GetAvailableAsync(Group, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new AvailableGroupManifestRead
        {
            HighestAvailable = atVersion ?? (refused ? null : Manifest()),
            Refused = refused,
        }));
        _groups.GetAsync(Group, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<WorkloadGroup?>(WorkloadGroup.Record(Group, "source", installedVersion, Now)));
        _manifests.GetAtVersionAsync("source", Group, Version, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(atVersion is null ? GroupManifestRead.Absent : new GroupManifestRead(atVersion, false)));
    }

    private void Location(WorkloadInstance row, AdapterSessionLocation location) =>
        _registry.LocateAsync(row.Id, Arg.Any<CancellationToken>()).Returns(location);

    [Fact]
    public async Task ARememberedDeployment_IsJudgedWithoutReadingRowsOrGroups()
    {
        var row = Row("adapter");
        Given([], Manifest(Workload("adapter", AdapterSession)));
        Location(row, new AdapterSessionLocation.Nowhere());
        var deployment = DeploymentStates.Of(workloads: [row.Deployed()], groups: [new InstalledGroup(Group, "source", Version)]);

        (await Reader().ReadRememberedAsync(deployment, PluginInstance, default)).Should().Be(AdapterSessionReading.Absent);

        _rows.ReceivedCalls().Should().BeEmpty();
        _groups.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task NoRows_NotSessionInstance()
    {
        Given([], Manifest());

        (await Reader().ReadAsync(PluginInstance, default)).Should().Be(AdapterSessionReading.NotSessionInstance);
    }

    [Fact]
    public async Task OnlyContainerRow_NotSessionInstance()
    {
        var row = Row("scanner");
        Given([row], Manifest(Workload("scanner", WorkloadHealthMode.Container)));
        Location(row, new AdapterSessionLocation.Here());

        (await Reader().ReadAsync(PluginInstance, default)).Should().Be(AdapterSessionReading.NotSessionInstance);
        await _registry.DidNotReceiveWithAnyArgs().LocateAsync(default, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SessionRowLocalOrRemote_Present(bool here)
    {
        AdapterSessionLocation location = here ? new AdapterSessionLocation.Here() : new AdapterSessionLocation.At("replica-peer");
        var up = Row("adapter");
        var down = Row("adapter-2");
        Given([up, down], Manifest(Workload("adapter", AdapterSession), Workload("adapter-2", AdapterSession)));
        Location(up, location);
        Location(down, new AdapterSessionLocation.Nowhere());

        (await Reader().ReadAsync(PluginInstance, default)).Should().Be(AdapterSessionReading.Present);
    }

    [Fact]
    public async Task UnknownAndNoSession_Unknown()
    {
        var unreadable = Row("adapter");
        var down = Row("adapter-2");
        Given([unreadable, down], Manifest(Workload("adapter", AdapterSession), Workload("adapter-2", AdapterSession)));
        Location(unreadable, new AdapterSessionLocation.NotKnownYet());
        Location(down, new AdapterSessionLocation.Nowhere());

        (await Reader().ReadAsync(PluginInstance, default)).Should().Be(AdapterSessionReading.Unknown);
    }

    [Fact]
    public async Task UnknownAndLocal_Present()
    {
        var unreadable = Row("adapter");
        var up = Row("adapter-2");
        Given([unreadable, up], Manifest(Workload("adapter", AdapterSession), Workload("adapter-2", AdapterSession)));
        Location(unreadable, new AdapterSessionLocation.NotKnownYet());
        Location(up, new AdapterSessionLocation.Here());

        (await Reader().ReadAsync(PluginInstance, default)).Should().Be(AdapterSessionReading.Present);
    }

    [Fact]
    public async Task AllNoSession_Absent()
    {
        var row = Row("adapter");
        Given([row], Manifest(Workload("adapter", AdapterSession)));
        Location(row, new AdapterSessionLocation.Nowhere());

        (await Reader().ReadAsync(PluginInstance, default)).Should().Be(AdapterSessionReading.Absent);
    }

    [Fact]
    public async Task APresentNonSessionRow_DoesNotMakeASessionInstancePresent()
    {
        var scanner = Row("scanner");
        var adapter = Row("adapter");
        Given([scanner, adapter], Manifest(Workload("scanner", WorkloadHealthMode.Container), Workload("adapter", AdapterSession)));
        Location(scanner, new AdapterSessionLocation.Here());
        Location(adapter, new AdapterSessionLocation.Nowhere());

        (await Reader().ReadAsync(PluginInstance, default)).Should().Be(AdapterSessionReading.Absent);
    }

    [Fact]
    public async Task ManifestRefused_Unknown()
    {
        var row = Row("adapter");
        Given([row], null, refused: true);
        Location(row, new AdapterSessionLocation.Nowhere());

        (await Reader().ReadAsync(PluginInstance, default)).Should().Be(AdapterSessionReading.Unknown);
    }

    [Fact]
    public async Task InstalledVersionWithoutADeclaration_Unknown()
    {
        var row = Row("adapter");
        Given([row], Manifest(Workload("adapter", AdapterSession)));
        _manifests.GetAtVersionAsync("source", Group, Version, Arg.Any<CancellationToken>()).Returns(Task.FromResult(GroupManifestRead.Absent));
        Location(row, new AdapterSessionLocation.Nowhere());

        (await Reader().ReadAsync(PluginInstance, default)).Should().Be(AdapterSessionReading.Unknown);
    }

    [Fact]
    public async Task TheManifestAtAVersionIsReadOnce()
    {
        var row = Row("adapter");
        Given([row], Manifest(Workload("adapter", AdapterSession)));
        Location(row, new AdapterSessionLocation.Nowhere());
        var reader = Reader();

        await reader.ReadAsync(PluginInstance, default);
        await reader.ReadAsync(PluginInstance, default);

        await _manifests.Received(1).GetAtVersionAsync("source", Group, Version, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFailedManifestReadIsNotCached()
    {
        var row = Row("adapter");
        Given([row], Manifest(Workload("adapter", AdapterSession)));
        _manifests.GetAtVersionAsync("source", Group, Version, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GroupManifestRead.Unreadable), Task.FromResult(new GroupManifestRead(Manifest(Workload("adapter", AdapterSession)), false)));
        Location(row, new AdapterSessionLocation.Nowhere());
        var reader = Reader();

        (await reader.ReadAsync(PluginInstance, default)).Should().Be(AdapterSessionReading.Unknown);
        (await reader.ReadAsync(PluginInstance, default)).Should().Be(AdapterSessionReading.Absent);
    }

    [Fact]
    public async Task TheStartedPluginsOwnManifest_ClassifiesItWithoutTheInstalledOne()
    {
        _groups.GetAsync(Group, Arg.Any<CancellationToken>()).Returns(Task.FromResult<WorkloadGroup?>(null));
        _manifests.GetAtVersionAsync("", Group, "2.0.0", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new GroupManifestRead(Manifest(Workload("scanner", WorkloadHealthMode.Container)), false)));
        _manifests.GetAtVersionAsync("", Group, "3.0.0", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new GroupManifestRead(Manifest(Workload("adapter", AdapterSession)), false)));
        _manifests.GetAtVersionAsync("", Group, "4.0.0", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GroupManifestRead.Unreadable));
        var reader = Reader();

        (await reader.DeclaresSessionAsync(Group, "2.0.0", default)).Should().BeFalse();
        (await reader.DeclaresSessionAsync(Group, "3.0.0", default)).Should().BeTrue();
        (await reader.DeclaresSessionAsync(Group, "4.0.0", default)).Should().BeNull();
        (await reader.DeclaresSessionAsync(Group, null, default)).Should().BeNull();
    }

    private void Session(WorkloadInstance row, DateTimeOffset? connectedAtUtc) =>
        _registry.GetSessionAsync(row.Id, Arg.Any<CancellationToken>()).Returns(new ValueTask<WorkloadSessionInfo?>(
            connectedAtUtc is { } at
                ? new WorkloadSessionInfo(row.Id, Guid.NewGuid(), "spec", new ProtocolRange("1.0", "1.0"), "1.0.0", null, at, at)
                : null));

    [Fact]
    public async Task TheLatestConnectOfThePresentSessionsIsTheCurrentOne()
    {
        var older = Row("adapter");
        var newer = Row("adapter-2");
        var gone = Row("adapter-3");
        Given([older, newer, gone], Manifest(
            Workload("adapter", AdapterSession), Workload("adapter-2", AdapterSession), Workload("adapter-3", AdapterSession)));
        Session(older, Now);
        Session(newer, Now.AddMinutes(7));
        Session(gone, null);

        (await Reader().LatestConnectedAtAsync(PluginInstance, default)).Should().Be(Now.AddMinutes(7));
    }

    [Fact]
    public async Task NoPresentSession_HasNoConnectTime()
    {
        var row = Row("adapter");
        Given([row], Manifest(Workload("adapter", AdapterSession)));
        Session(row, null);

        (await Reader().LatestConnectedAtAsync(PluginInstance, default)).Should().BeNull();
    }

    [Fact]
    public async Task ANonSessionWorkloadsSession_IsNotTheAdapterSession()
    {
        var scanner = Row("scanner");
        var adapter = Row("adapter");
        Given([scanner, adapter], Manifest(Workload("scanner", WorkloadHealthMode.Container), Workload("adapter", AdapterSession)));
        Session(scanner, Now.AddHours(1));
        Session(adapter, null);

        (await Reader().LatestConnectedAtAsync(PluginInstance, default)).Should().BeNull();
    }

    [Fact]
    public async Task AnUnreadableManifest_HasNoConnectTime()
    {
        var row = Row("adapter");
        Given([row], null, refused: true);
        Session(row, Now);

        (await Reader().LatestConnectedAtAsync(PluginInstance, default)).Should().BeNull();
    }
}
