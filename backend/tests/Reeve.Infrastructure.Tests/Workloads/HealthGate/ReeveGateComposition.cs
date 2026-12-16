using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Tests.Plugins.Workloads;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core.Update;
using Reeve.Workloads.DependencyInjection;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.Tests.Workloads.HealthGate;

internal sealed class ReeveGateComposition : IDisposable
{
    public const string GroupId = "acme.zwave";
    public const string SourceKey = "local";
    public const string FromVersion = "1.0.0";
    public const string ToVersion = "1.1.0";
    public static readonly Guid GroupInstance = Guid.Parse("5b0c1f7e-2a44-4c1e-9d3a-7e6f1a2b3c4d");
    public static readonly TimeSpan GateTimeout = TimeSpan.FromMinutes(5);

    private readonly ServiceProvider root;
    private readonly IServiceScope scope;

    private ReeveGateComposition(ServiceProvider root, WorkloadPresenceStoreFake presence, CannedStatus status)
    {
        this.root = root;
        scope = root.CreateScope();
        Presence = presence;
        Status = status;
    }

    public WorkloadPresenceStoreFake Presence { get; }

    public CannedStatus Status { get; }

    public IServiceProvider Services => scope.ServiceProvider;

    public static IServiceCollection Compose(
        IReadOnlyDictionary<string, GroupManifestRead> manifestsByVersion,
        IEnumerable<(Guid Id, string WorkloadId)> rows,
        DateTimeOffset now,
        IWorkloadPresenceStore presence,
        CannedStatus status,
        Action<ReeveWorkloadsHostPorts> seams,
        string settingsRow = GatewaySettingsRowData.DockerRow,
        Action<ReeveWorkloadsBuilder>? builder = null)
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDataProtection();
        var workloads = services.AddReeveWorkloads(configuration, seams)
            .AddEngine().AddKubernetesProvider().AddDockerProvider().AddManualProvider();

        var settingsSource = new Reeve.Workloads.Testing.InMemoryWorkloadOrchestratorSettingsSource(
            JsonSerializer.Deserialize<Reeve.Workloads.Abstractions.Contracts.WorkloadOrchestratorSettings>(settingsRow));
        var identity = Substitute.For<IWorkloadInstallationIdentity>();
        identity.GetInstallationIdAsync(Arg.Any<CancellationToken>()).Returns("install-1");

        services.AddSingleton<IWorkloadOrchestratorSettingsSource>(settingsSource);
        services.AddSingleton(GatewaySettingsDoubles.Json(settingsRow));
        services.AddSingleton<IWorkloadGroupManifestSource>(new FakeManifests(manifestsByVersion));
        services.AddSingleton<IWorkloadGroupRepository>(new FakeGroups());
        services.AddSingleton<IWorkloadInstanceRepository>(new FakeInstances(rows));
        services.AddSingleton(identity);
        services.AddSingleton<IWorkloadPresenceStore>(presence);
        services.AddGatewayEndpointOptions(configuration);
        services.AddSingleton<Reeve.Infrastructure.Applications.IPluginPoolWorkloads>(new FixedPluginPoolWorkloads());
        services.AddScoped<IWorkloadHostBootstrapSource, ReeveWorkloadHostBootstrapSource>();
        services.AddSingleton<IWorkloadCredentialPort>(new WorkloadCredentialPort(Substitute.For<IWorkloadTokenService>(), new FixedPluginPoolWorkloads(), FixedPluginPoolWorkloads.Tokens(), new Reeve.Infrastructure.Tests.Cameras.MediaPlane.FixedMediaPlaneCredentials()));
        builder?.Invoke(workloads);

        foreach (var missing in workloads.FindMissingHostPorts())
        {
            services.AddSingleton(missing.Port, Substitute.For([missing.Port], null));
        }

        var registry = services.Last(d => d.ServiceType == typeof(IWorkloadProviderRegistry));
        services.Remove(registry);
        services.AddSingleton<IWorkloadProviderRegistry>(sp => new CannedStatusRegistry(
            (IWorkloadProviderRegistry)ActivatorUtilities.CreateInstance(sp, registry.ImplementationType!), status));
        services.AddSingleton<IWorkloadClock>(new FixedClock(now));
        return services;
    }

    public static ReeveGateComposition Build(
        IReadOnlyDictionary<string, GroupManifestRead> manifestsByVersion,
        IEnumerable<(Guid Id, string WorkloadId)> rows,
        DateTimeOffset now,
        string settingsRow = """{"provider":"docker"}""")
    {
        var presence = new WorkloadPresenceStoreFake();
        var status = new CannedStatus();
        var services = Compose(
            manifestsByVersion, rows, now, presence, status, ports => ports.UseReeveSessionSeams(), settingsRow);
        return new ReeveGateComposition(services.BuildServiceProvider(), presence, status);
    }

    public static ReeveGateComposition From(IServiceCollection services, WorkloadPresenceStoreFake presence, CannedStatus status)
        => new(services.BuildServiceProvider(), presence, status);

    public Task<WorkloadUpdatePlan> PlanAsync()
    {
        var port = typeof(GroupManifestUpdatePlanner).GetInterface("IWorkloadUpdatePlanner")!;
        var planner = (GroupManifestUpdatePlanner)Services.GetRequiredService(port);
        return planner.BuildPlanAsync(GroupInstance, ToVersion);
    }

    public static WorkloadHealthGateTickRequest Forward(WorkloadUpdatePlanItem item, DateTimeOffset appliedAtUtc) => new()
    {
        Reference = item.Reference,
        InstanceId = item.Reference.InstanceId,
        ExpectedSpecHash = item.TargetSpec.SpecHash,
        OutgoingSpecHash = item.PreviousSpec?.SpecHash is { Length: > 0 } previous
            && !string.Equals(previous, item.TargetSpec.SpecHash, StringComparison.Ordinal)
                ? previous
                : null,
        ApplyTimestampUtc = appliedAtUtc,
        ToVersion = ToVersion,
        CurrentExtensions = item.CurrentExtensions,
        CandidateExtensions = item.CandidateExtensions,
        Certification = item.Certification,
        Timeout = GateTimeout,
    };

    public static WorkloadHealthGateTickRequest Rollback(WorkloadUpdatePlanItem item) => new()
    {
        Reference = item.Reference,
        InstanceId = item.Reference.InstanceId,
        ExpectedSpecHash = item.PreviousSpec!.SpecHash,
        ApplyTimestampUtc = DateTimeOffset.MinValue,
        ToVersion = FromVersion,
        CurrentExtensions = item.CurrentExtensions,
        CandidateExtensions = item.CurrentExtensions,
        Certification = item.PreviousCertification,
        Timeout = GateTimeout,
    };

    public Task<WorkloadHealthGateTickResult> TickAsync(
        WorkloadHealthGateTickRequest request, CancellationToken cancellationToken = default)
        => Services.GetRequiredService<IWorkloadUpdateHealthGate>().EvaluateTickAsync(request, cancellationToken);

    public void Dispose()
    {
        scope.Dispose();
        root.Dispose();
    }

    internal sealed class CannedStatus
    {
        public WorkloadStatus Current { get; set; } = new()
        {
            Phase = WorkloadProviderPhase.Ready,
            ProviderReady = true,
            Message = "1/1 ready.",
        };
    }

    private sealed class CannedStatusRegistry(IWorkloadProviderRegistry inner, CannedStatus status)
        : IWorkloadProviderRegistry
    {
        public IReadOnlyCollection<WorkloadProviderId> RegisteredProviders => inner.RegisteredProviders;

        public IReadOnlyCollection<WorkloadProviderDescriptor> Descriptors => inner.Descriptors;

        public WorkloadProviderDescriptor Describe(WorkloadProviderId provider) => inner.Describe(provider);

        public IWorkloadProvider Resolve(WorkloadProviderId provider)
            => TryResolve(provider) ?? throw new WorkloadProviderNotRegisteredException(provider);

        public IWorkloadProvider? TryResolve(WorkloadProviderId provider)
        {
            var real = inner.TryResolve(provider);
            if (real is null || provider == ManualProvider.Id)
            {
                return real;
            }

            var canned = Substitute.For<IWorkloadProvider>();
            canned.Descriptor.Returns(real.Descriptor);
            canned.GetStatusAsync(Arg.Any<WorkloadRef>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(status.Current));
            return canned;
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : IWorkloadClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }

    private sealed class FakeManifests(IReadOnlyDictionary<string, GroupManifestRead> byVersion)
        : IWorkloadGroupManifestSource
    {
        public Task<AvailableGroupManifestRead> GetAvailableAsync(string groupId, CancellationToken cancellationToken = default)
            => Task.FromResult(new AvailableGroupManifestRead { HighestAvailable = byVersion[ToVersion].Manifest });

        public Task<GroupManifestRead> GetAtVersionAsync(
            string sourceKey, string groupId, string version, CancellationToken cancellationToken = default)
            => Task.FromResult(byVersion.TryGetValue(version, out var read) ? read : GroupManifestRead.Absent);
    }

    private sealed class FakeGroups : IWorkloadGroupRepository
    {
        private readonly WorkloadGroup row = WorkloadGroup.Record(GroupId, SourceKey, FromVersion, DateTimeOffset.UnixEpoch);

        public Task<WorkloadGroup?> GetAsync(string groupId, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkloadGroup?>(row);

        public Task<bool> TryAddAsync(WorkloadGroup group, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task UpdateAsync(WorkloadGroup group, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeInstances(IEnumerable<(Guid Id, string WorkloadId)> rows) : IWorkloadInstanceRepository
    {
        private readonly List<WorkloadInstance> all = rows
            .Select(r => WorkloadInstance.Create(r.Id, GroupInstance, GroupId, r.WorkloadId, DateTimeOffset.UnixEpoch))
            .ToList();

        public Task<WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(all.FirstOrDefault(i => i.Id == id));

        public Task<WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId, CancellationToken cancellationToken = default)
            => Task.FromResult(all.FirstOrDefault(i => i.GroupInstanceId == pluginInstanceId && i.WorkloadId == workloadId));

        public Task<IReadOnlyList<WorkloadInstance>> ListByPluginInstanceAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(all.Where(i => i.GroupInstanceId == pluginInstanceId).ToList());

        public Task<IReadOnlyList<WorkloadInstance>> ListByStateAsync(WorkloadInstanceState state, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(all.Where(i => i.State == state).ToList());

        public Task<IReadOnlyList<WorkloadInstance>> ListAllAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(all.ToList());

        public Task<IReadOnlyDictionary<WorkloadInstanceState, int>> CountByStateAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<WorkloadInstanceState, int>>(new Dictionary<WorkloadInstanceState, int>());

        public Task AddAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<bool> TrySetRestoreBindingUnresolvedAsync(Guid workloadInstanceId, DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task DeleteAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
