using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadParameterEditEncryptionTests
{
    [Fact]
    public async Task Parameter_edit_stores_the_password_encrypted()
    {
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "test.module", "worker", DateTimeOffset.UtcNow);
        var manifest = new WorkloadManifest
        {
            Id = "worker", DisplayName = "Worker", Image = default!, Kind = default!, Health = default!,
            Parameters = [new WorkloadParameter { Name = "password", Type = WorkloadParameterType.Password }],
        };
        instance.SetResolvedParameters(new Dictionary<string, string?> { ["password"] = "old-secret" }, DateTimeOffset.UtcNow);
        var codec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(new EphemeralDataProtectionProvider());
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
        {
            WorkloadManifest = manifest,
            ResolvedParameters = new Dictionary<string, string?> { ["password"] = "old-secret" },
            Settings = new WorkloadOrchestratorSettings(),
            Bootstrap = new WorkloadBootstrapContext { InstanceId = instance.GroupInstanceId, SecretName = "reeve-wl-secret" },
            EffectiveProvider = KubernetesProvider.Descriptor,
            Namer = DefaultWorkloadResourceNamer.Instance,
        }));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkloadEngineForTest(new ConfigurationBuilder().Build());
        services.AddSingleton<IWorkloadInstanceRepository>(rows);
        services.AddSingleton<IWorkloadReconcileInputsProvider>(inputs);
        services.AddSingleton(codec);

        using var provider = services.BuildServiceProvider();
        var edit = provider.GetRequiredService<IWorkloadParameterEditService>();
        var judged = WorkloadPrivilegeRequirementsPolicy.Fingerprint(new Dictionary<string, WorkloadPrivilegeRequirements>
        {
            [manifest.Id] = WorkloadPrivilegeRequirements.FromWorkload(manifest, new Dictionary<string, string> { ["password"] = "new-secret" }),
        });
        var result = await edit.UpdateParametersAsync(instance.Id, new Dictionary<string, string?> { ["password"] = "new-secret" }, null,
            new WorkloadWritePrecondition { RequirementsFingerprint = judged });

        result.Outcome.Should().Be(WorkloadParameterEditOutcome.Success, result.Error);
        instance.GetResolvedParameters()["password"].Should().StartWith("enc:v1:");
        codec.Unprotect(manifest, instance.GetResolvedParameters())["password"].Should().Be("new-secret");
    }
}
