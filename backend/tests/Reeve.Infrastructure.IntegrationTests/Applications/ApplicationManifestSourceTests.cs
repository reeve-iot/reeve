using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Domain.Applications;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Applications;

[Collection("InfrastructureIntegration")]
public sealed class ApplicationManifestSourceTests
{
    private const string TypeId = "matter-bridge";
    private const string CurrentVersion = "2.0.0";

    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private readonly ApplicationTypeCatalog catalog = new(CurrentVersion);

    [Fact]
    public async Task The_current_version_is_read_from_the_build()
    {
        await using var db = TestDbContextFactory.Create(nameof(The_current_version_is_read_from_the_build));

        var read = await Source(db).GetAtVersionAsync(ApplicationManifestSource.SourceKey, TypeId, CurrentVersion);

        read.Refused.Should().BeFalse();
        read.Manifest.Should().BeSameAs(catalog.Find(TypeId)!.Deployment);
    }

    [Fact]
    public async Task An_earlier_version_is_read_from_the_manifest_recorded_when_it_was_deployed()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_earlier_version_is_read_from_the_manifest_recorded_when_it_was_deployed));
        var recorded = catalog.Find(TypeId)!.DeploymentJson.Replace("Reeve Bridge", "Recorded Bridge", StringComparison.Ordinal);
        db.WorkloadApplicationReleases.Add(new WorkloadApplicationRelease(TypeId, "1.0.0", recorded, Now));
        await db.SaveChangesAsync();

        var read = await Source(db).GetAtVersionAsync(ApplicationManifestSource.SourceKey, TypeId, "1.0.0");

        read.Refused.Should().BeFalse();
        read.Manifest!.Workloads.Single().Parameters
            .Single(parameter => parameter.Name == "deviceName").Default.Should().Be("Recorded Bridge");
    }

    [Fact]
    public async Task An_earlier_version_never_recorded_is_absent()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_earlier_version_never_recorded_is_absent));

        var read = await Source(db).GetAtVersionAsync(ApplicationManifestSource.SourceKey, TypeId, "1.0.0");

        read.Should().Be(GroupManifestRead.Absent);
    }

    [Fact]
    public async Task A_recorded_manifest_this_build_refuses_is_unreadable()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_recorded_manifest_this_build_refuses_is_unreadable));
        db.WorkloadApplicationReleases.Add(new WorkloadApplicationRelease(TypeId, "1.0.0", """{"workloads":"no"}""", Now));
        await db.SaveChangesAsync();

        var read = await Source(db).GetAtVersionAsync(ApplicationManifestSource.SourceKey, TypeId, "1.0.0");

        read.Should().Be(GroupManifestRead.Unreadable);
    }

    [Fact]
    public async Task The_routed_source_asks_the_plugins_for_any_group_that_is_not_an_application_type()
    {
        await using var db = TestDbContextFactory.Create(nameof(The_routed_source_asks_the_plugins_for_any_group_that_is_not_an_application_type));
        var plugins = Substitute.For<IWorkloadGroupManifestSource>();
        plugins.GetAvailableAsync("zigbee2mqtt", Arg.Any<CancellationToken>()).Returns(AvailableGroupManifestRead.Nothing);
        var routed = new RoutedWorkloadGroupManifestSource(catalog, Source(db), plugins);

        var application = await routed.GetAvailableAsync(TypeId);
        await routed.GetAvailableAsync("zigbee2mqtt");

        application.HighestAvailable.Should().BeSameAs(catalog.Find(TypeId)!.Deployment);
        await plugins.Received(1).GetAvailableAsync("zigbee2mqtt", Arg.Any<CancellationToken>());
        await plugins.DidNotReceive().GetAvailableAsync(TypeId, Arg.Any<CancellationToken>());
    }

    private ApplicationManifestSource Source(ReeveDbContext db)
        => new(catalog, db, NullLogger<ApplicationManifestSource>.Instance);
}
