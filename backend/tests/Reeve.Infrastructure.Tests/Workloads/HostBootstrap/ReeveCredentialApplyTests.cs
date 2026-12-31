using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Reeve.Workloads.Testing;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostBootstrap.ReeveBootstrapComposition;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class ReeveCredentialApplyTests
{
    private const string TokenEnvName = "REEVE_WORKLOAD_TOKEN";

    private static readonly Guid[] Instances = [ControllerId, BridgeId];

    public static TheoryData<string> Providers() => new(DockerProvider.Id.Value, KubernetesProvider.Id.Value);

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_first_apply_gives_each_instance_its_own_live_token_whether_or_not_its_manifest_declares_one(string provider)
    {
        var tokens = new RecordingWorkloadTokenService();
        var runtime = new Runtime();
        using var composition = await BuildAsync(Row(provider), Port(tokens), runtime.Provider);

        foreach (var id in Instances)
        {
            await composition.ReconcileAsync(id);
        }

        tokens.MintedFor.Should().BeEquivalentTo(Instances);
        foreach (var id in Instances)
        {
            var held = runtime.TokenOf(id);
            (await tokens.ResolveAsync(held))!.InstanceId.Should().Be(id);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_re_apply_does_not_rotate_the_token(string provider)
    {
        var tokens = new RecordingWorkloadTokenService();
        var runtime = new Runtime();
        using var composition = await BuildAsync(Row(provider), Port(tokens), runtime.Provider);
        foreach (var id in Instances)
        {
            await composition.ReconcileAsync(id);
        }

        var first = Instances.ToDictionary(id => id, runtime.TokenOf);
        for (var reapply = 0; reapply < 3; reapply++)
        {
            foreach (var id in Instances)
            {
                await ForceReapplyAsync(composition, id);
                await composition.ReconcileAsync(id);
            }
        }

        foreach (var id in Instances)
        {
            composition.ProviderFor(WorkloadProviderId.Parse(provider)).ApplyCountFor(id).Should().Be(4);
            runtime.TokenOf(id).Should().Be(first[id]);
        }

        tokens.MintCount.Should().Be(Instances.Length);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task An_instance_with_a_provisioned_token_keeps_it_across_pods(string provider)
    {
        var tokens = new RecordingWorkloadTokenService();
        var runtime = new Runtime();
        foreach (var id in Instances)
        {
            tokens.Seed($"rwt_provisioned_{id:N}", id);
            runtime.Held[id] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TokenEnvName] = $"rwt_provisioned_{id:N}",
                ["REEVE_GATEWAY_URL"] = "ws://reeve-backend:8080/hubs/workloads",
            };
        }

        using var composition = await BuildAsync(Row(provider), Port(tokens), runtime.Provider);
        foreach (var id in Instances)
        {
            await composition.ReconcileAsync(id);
            await ForceReapplyAsync(composition, id);
            await composition.ReconcileAsync(id);
        }

        foreach (var id in Instances)
        {
            composition.ProviderFor(WorkloadProviderId.Parse(provider)).ApplyCountFor(id).Should().Be(2);
            runtime.TokenOf(id).Should().Be($"rwt_provisioned_{id:N}");
        }

        tokens.MintCount.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_token_revoked_since_the_last_apply_is_replaced_once_and_the_replacement_kept(string provider)
    {
        var tokens = new RecordingWorkloadTokenService();
        var runtime = new Runtime();
        runtime.Held[BridgeId] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TokenEnvName] = "rwt_revoked",
        };
        using var composition = await BuildAsync(Row(provider), Port(tokens), runtime.Provider);

        await composition.ReconcileAsync(BridgeId);
        var replacement = runtime.TokenOf(BridgeId);
        for (var reapply = 0; reapply < 2; reapply++)
        {
            await ForceReapplyAsync(composition, BridgeId);
            await composition.ReconcileAsync(BridgeId);
        }

        replacement.Should().NotBe("rwt_revoked");
        runtime.TokenOf(BridgeId).Should().Be(replacement);
        tokens.MintedFor.Should().ContainSingle().Which.Should().Be(BridgeId);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_rotation_puts_a_fresh_token_on_the_running_workload_without_another_write(string provider)
    {
        var runtime = new Runtime();
        using var composition = await BuildAsync(Row(provider), StoredTokens(), runtime.Provider);
        await composition.ReconcileAsync(BridgeId);
        var before = runtime.TokenOf(BridgeId);
        var tokens = composition.Services.GetRequiredService<IWorkloadTokenService>();

        await tokens.RotateAsync(BridgeId);
        await composition.ReconcileAsync(BridgeId);

        runtime.TokenOf(BridgeId).Should().NotBe(before);
        (await tokens.ResolveAsync(before)).Should().BeNull();
        (await tokens.ResolveAsync(runtime.TokenOf(BridgeId)))!.InstanceId.Should().Be(BridgeId);
    }

    [Fact]
    public async Task A_rotation_does_not_re_apply_a_workload_whose_provider_materialises_nothing()
    {
        using var composition = await BuildAsync(Row(ManualProvider.Id.Value), StoredTokens());
        await composition.ReconcileAsync(BridgeId);
        var applies = composition.ProviderFor(ManualProvider.Id).ApplyCountFor(BridgeId);

        await composition.Services.GetRequiredService<IWorkloadTokenService>().RotateAsync(BridgeId);
        await composition.ReconcileAsync(BridgeId);

        composition.ProviderFor(ManualProvider.Id).ApplyCountFor(BridgeId).Should().Be(applies);
    }

    private static Action<IServiceCollection> StoredTokens()
    {
        var database = Guid.NewGuid().ToString("N");
        return services =>
        {
            services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database));
            services.AddSingleton(Substitute.For<IAuditWriter>());
            services.AddSingleton(Substitute.For<IWorkloadSessionTerminator>());
            services.AddSingleton(Substitute.For<IActiveWorkloadIntentProvider>());
            services.AddScoped<IWorkloadTokenService, WorkloadTokenService>();
            services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneCredentials>(new Reeve.Infrastructure.Tests.Cameras.MediaPlane.FixedMediaPlaneCredentials());
            services.AddScoped<IWorkloadCredentialPort, WorkloadCredentialPort>();
        };
    }

    private static Action<IServiceCollection> Port(RecordingWorkloadTokenService tokens) => services =>
    {
        services.AddScoped<IWorkloadTokenService>(_ => tokens);
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneCredentials>(new Reeve.Infrastructure.Tests.Cameras.MediaPlane.FixedMediaPlaneCredentials());
        services.AddScoped<IWorkloadCredentialPort, WorkloadCredentialPort>();
    };

    private static async Task ForceReapplyAsync(ReeveBootstrapComposition composition, Guid id)
    {
        var instance = await composition.InstanceAsync(id);
        instance.SetAppliedSpecHash(null, DateTimeOffset.UtcNow);
        await composition.Services.GetRequiredService<IWorkloadInstanceRepository>().UpdateAsync(instance);
    }

    private sealed class Runtime
    {
        public ConcurrentDictionary<Guid, IReadOnlyDictionary<string, string>> Held { get; } = new();

        public string TokenOf(Guid id)
        {
            Held.Should().ContainKey(id);
            Held[id].Should().ContainKey(TokenEnvName);
            return Held[id][TokenEnvName];
        }

        public IWorkloadProvider Provider(IServiceProvider services, InMemoryWorkloadProvider inner)
            => new CredentialWritingProvider(services, inner, Held);
    }

    private sealed class CredentialWritingProvider(
        IServiceProvider services,
        InMemoryWorkloadProvider inner,
        ConcurrentDictionary<Guid, IReadOnlyDictionary<string, string>> runtime) : IWorkloadProvider
    {
        private static readonly IReadOnlyDictionary<string, string> Nothing = new Dictionary<string, string>();

        public WorkloadProviderDescriptor Descriptor => inner.Descriptor;

        public async Task<WorkloadApplyResult> ApplyAsync(
            WorkloadDesiredSpec spec,
            IProgress<WorkloadApplyProgress>? progress,
            CancellationToken cancellationToken = default,
            bool forceConflicts = false)
        {
            var credentials = WorkloadSpecCredentials.Of(spec);
            if (credentials.Refusal is { } refusal)
            {
                return WorkloadApplyResult.Failed(WorkloadApplyReason.Rejected, refusal);
            }

            var resolved = Nothing;
            if (credentials.Credentials.Count > 0)
            {
                using var scope = services.CreateScope();
                resolved = await credentials.ResolveAsync(
                    scope.ServiceProvider.GetRequiredService<IWorkloadCredentialPort>(),
                    spec.InstanceId,
                    runtime.GetValueOrDefault(spec.InstanceId) ?? Nothing,
                    cancellationToken);
            }

            var result = await inner.ApplyAsync(spec, progress, cancellationToken, forceConflicts);
            if (result.Succeeded)
            {
                runtime[spec.InstanceId] = credentials.Credentials
                    .SelectMany(c => c.Names.Select(name => (name, value: resolved.GetValueOrDefault(c.CredentialId, string.Empty))))
                    .ToDictionary(entry => entry.name, entry => entry.value, StringComparer.Ordinal);
            }

            return result;
        }

        public Task TeardownAsync(WorkloadRef reference, bool retainVolumes, CancellationToken cancellationToken = default)
            => inner.TeardownAsync(reference, retainVolumes, cancellationToken);

        public Task SuspendAsync(WorkloadRef reference, CancellationToken cancellationToken = default)
            => inner.SuspendAsync(reference, cancellationToken);

        public Task ResumeAsync(WorkloadRef reference, CancellationToken cancellationToken = default)
            => inner.ResumeAsync(reference, cancellationToken);

        public Task<WorkloadStatus> GetStatusAsync(WorkloadRef reference, CancellationToken cancellationToken = default)
            => inner.GetStatusAsync(reference, cancellationToken);

        public Task<IReadOnlyDictionary<WorkloadRef, WorkloadStatus>> GetStatusesAsync(
            IReadOnlyList<WorkloadRef> references, CancellationToken cancellationToken = default)
            => inner.GetStatusesAsync(references, cancellationToken);

        public Task<WorkloadPreflightResult> PreflightAsync(WorkloadDesiredSpec spec, CancellationToken cancellationToken = default)
            => inner.PreflightAsync(spec, cancellationToken);

        public Task<WorkloadLogs> GetRecentLogsAsync(
            WorkloadRef reference, int tailLines, bool previousContainer, CancellationToken cancellationToken = default)
            => inner.GetRecentLogsAsync(reference, tailLines, previousContainer, cancellationToken);

        public Task<WorkloadLogs> GetRecentLogsAsync(
            WorkloadRef reference, int tailLines, bool previousContainer, string? replica, CancellationToken cancellationToken = default)
            => inner.GetRecentLogsAsync(reference, tailLines, previousContainer, replica, cancellationToken);

        public Task<WorkloadAttachmentExistence> GetAttachmentExistenceAsync(
            IReadOnlyList<string> attachments, CancellationToken cancellationToken = default)
            => inner.GetAttachmentExistenceAsync(attachments, cancellationToken);
    }
}
