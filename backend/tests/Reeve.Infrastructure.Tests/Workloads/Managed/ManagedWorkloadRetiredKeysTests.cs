using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.Managed;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Managed;

public sealed class ManagedWorkloadRetiredKeysTests
{
    private static AppliedSnapshotLoader<TConfig> LoaderFor<TConfig>(Reeve.Application.Configuration.Snapshots.IAppliedSnapshotDescriptor<TConfig> descriptor)
        where TConfig : class
    {
        var time = new FakeTimeProvider();
        return new AppliedSnapshotLoader<TConfig>(
            descriptor, new AppliedSnapshotCodec<TConfig>(descriptor, c => c.Get<TConfig>()), new EphemeralDataProtectionProvider(), Substitute.For<ISecretResolver>(),
            new KnownSecretRegistry(8, null, 20_000, time), new AppliedSnapshotBudget(TimeSpan.FromSeconds(5)), time);
    }

    [Fact]
    public async Task A_stored_snapshot_with_a_key_that_was_never_a_setting_is_still_refused()
    {
        var loader = LoaderFor(new WorkloadOrchestratorDescriptor());

        var installed = await loader.LoadAsync(1, "sha", """{"config":{"Provider":"docker","NeverASetting":1},"schema":1}""", CancellationToken.None);

        installed.Record.Should().BeNull();
        installed.Problem.Should().NotBeNull();
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task A_stored_snapshot_that_still_holds_the_removed_unpinned_images_key_loads_and_is_served(string stored)
    {
        var loader = LoaderFor(new WorkloadOrchestratorDescriptor());

        var installed = await loader.LoadAsync(1, "sha", $$"""{"config":{"AllowUnpinnedImages":{{stored}},"Provider":"docker"},"schema":1}""", CancellationToken.None);

        installed.Problem.Should().BeNull();
        var kit = new ManagedWorkloadKit(providersManaged: false, orchestratorManaged: true);
        await kit.StoreRowsAsync(new Reeve.Workloads.Abstractions.Contracts.WorkloadOrchestratorSettings());
        kit.Serve(FeatureKeys.WorkloadOrchestrator, installed.Record);
        (await kit.Source.GetAsync()).Provider.Should().Be(Reeve.Workloads.Providers.Docker.DockerProvider.Id);
    }

    [Fact]
    public void A_declaration_without_the_removed_key_is_accepted_and_one_with_it_is_refused_with_the_way_out()
    {
        var descriptor = new WorkloadOrchestratorDescriptor();

        descriptor.Validate(new DeclaredWorkloadOrchestrator { Provider = "docker" }).Should().BeEmpty();
        descriptor.Validate(new DeclaredWorkloadOrchestrator { Provider = "docker", AllowUnpinnedImages = true })
            .Should().ContainSingle().Which.Should().Contain("AllowUnpinnedImages was removed in 1.5.0").And.Contain("delete the key");
    }
}
