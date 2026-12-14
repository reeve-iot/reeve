using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Domain;
using Reeve.Workloads.EntityFrameworkCore;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Testing;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class BootPinRetryTests
{
    [Fact]
    public async Task A_boot_pin_retry_skips_a_row_whose_fresh_requirements_left_the_operator_network()
    {
        const string databaseName = nameof(A_boot_pin_retry_skips_a_row_whose_fresh_requirements_left_the_operator_network);
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var ownerId = Guid.NewGuid();
        const string moduleId = "acme.boot-pin";
        var grant = new PluginGrant(Guid.NewGuid(), moduleId, [PluginPermissions.WorkloadsDeploy], [], [], DateTimeOffset.UtcNow, installedVersion: "1.0.0");
        grant.SetConsentedProfile(new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            ["camera"] = new() { Kind = WorkloadKind.SingleNode, NetworkMode = WorkloadNetworkMode.OperatorNetwork },
        })
        {
            AttachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["camera"] = ["iot-vlan"] },
        }, DateTimeOffset.UtcNow);
        db.PluginGrants.Add(grant);
        var row = WorkloadInstance.Create(Guid.NewGuid(), ownerId, moduleId, "camera", DateTimeOffset.UtcNow);
        row.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, DateTimeOffset.UtcNow);
        db.Workloads().WorkloadInstances.Add(row);
        await db.SaveAllAsync();

        await using var peer = await TestDbContextFactory.CreateAsync(databaseName, ensureFresh: false, ensureCreated: false);
        var repository = new WorkloadInstanceRepository(db.Workloads(), Substitute.For<IWorkloadStatusRealtimeNotifier>());
        var lifecycle = new DatabaseLifecycle(repository);
        var requirements = Substitute.For<IWorkloadRequirementsService>();
        var reads = 0;
        requirements.ForParameterEditAsync(row.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    var concurrent = await peer.Workloads().WorkloadInstances.SingleAsync(item => item.Id == row.Id);
                    concurrent.SetAppliedSpecHash("operator-write", DateTimeOffset.UtcNow.AddSeconds(1));
                    await peer.Workloads().SaveChangesAsync();
                }

                return RequirementsFor(reads == 1 ? WorkloadNetworkMode.OperatorNetwork : WorkloadNetworkMode.Cluster);
            });
        var attachmentPins = Substitute.For<IAttachmentPinBuilder>();
        attachmentPins.PinsAsync(Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, WorkloadAttachmentPin>(StringComparer.Ordinal)
            {
                ["camera"] = new WorkloadAttachmentPin { Mode = WorkloadNetworkMode.OperatorNetwork, AttachmentNames = ["iot-vlan"] },
            });
        var services = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton<IWorkloadInstanceRepository>(repository)
            .AddSingleton<IWorkloadLifecycleService>(lifecycle)
            .AddSingleton(requirements)
            .AddSingleton(Substitute.For<IWorkloadConsentEnforcer>())
            .AddSingleton(Substitute.For<Reeve.Infrastructure.Applications.IApplicationConsentEnforcer>())
            .AddSingleton(Substitute.For<Reeve.Infrastructure.Applications.IApplicationTypeCatalog>())
            .AddSingleton(attachmentPins)
            .AddScoped<IDeploymentConsentStore>(sp => HostModuleStore.ConsentStore(sp.GetRequiredService<ReeveDbContext>()))
            .BuildServiceProvider();
        var step = new WorkloadHostBootStep(
            services.GetRequiredService<IServiceScopeFactory>(), Substitute.For<Reeve.Infrastructure.Workloads.Managed.IManagedWorkloadSettings>(),
            Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(), NullLogger<WorkloadHostBootStep>.Instance);

        await step.StartAsync(CancellationToken.None);

        reads.Should().Be(2);
        (await db.Workloads().WorkloadInstances.AsNoTracking().SingleAsync(item => item.Id == row.Id))
            .ReadAttachmentPin().Value.Should().BeNull();
    }

    private static WorkloadRequirementsResult RequirementsFor(WorkloadNetworkMode mode)
        => WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
        {
            After = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
            {
                ["camera"] = new() { Kind = WorkloadKind.SingleNode, NetworkMode = mode },
            },
            Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
            AddedWorkloadIds = [],
            RemovedWorkloadIds = [],
            Fingerprint = "boot-pin",
        });

    private sealed class DatabaseLifecycle(IWorkloadInstanceRepository repository) : IWorkloadLifecycleService
    {
        public Task<WorkloadForgetResult> ForgetAsync(
            Guid workloadInstanceId, Guid? actingUserId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<WorkloadGroupAdoptOutcome> AdoptGroupAsync(string moduleId, string sourceKey, string? installedVersion, CancellationToken cancellationToken = default)
            => Task.FromResult(WorkloadGroupAdoptOutcome.Unchanged);

        public async Task<bool> PinAttachmentAsync(Guid workloadInstanceId, WorkloadAttachmentPin? pin, CancellationToken cancellationToken = default)
        {
            var row = await repository.GetByIdAsync(workloadInstanceId, cancellationToken);
            if (row is null)
            {
                return false;
            }

            row.PinAttachment(pin, DateTimeOffset.UtcNow);
            await repository.UpdateAsync(row, cancellationToken);
            return true;
        }

        public Task<WorkloadMaterializeResult> MaterializeAsync(WorkloadGroupInstall install, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task BeginUninstallAsync(Guid pluginInstanceId, WorkloadRetention retention, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SuspendAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ResumeAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetParametersAsync(Guid workloadInstanceId, IReadOnlyDictionary<string, string?> resolvedParameters, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CompleteTeardownAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
