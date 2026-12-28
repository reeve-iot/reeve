using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.Infrastructure.Tests.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class VirtualDevicesDemoContentSeederIndexTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"demo-seeder-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
    private readonly IResourceIndexService indexes = Substitute.For<IResourceIndexService>();
    private readonly IPluginRepositoryService repositories = Substitute.For<IPluginRepositoryService>();
    private readonly User administrator = new(Guid.NewGuid(), "admin", "Admin", null, UserStatus.Active, true);
    private readonly IndexConfig official = DeclaredIndexes.Index("reeve-index");
    private readonly ResourceIndex stored;

    public VirtualDevicesDemoContentSeederIndexTests()
    {
        stored = new ResourceIndex(Guid.NewGuid(), "Official", official.Url, "main", 0, null, administrator.Id, Now);
        db.Users.Add(administrator);
        db.ResourceIndexes.Add(stored);
        db.PluginRepositories.Add(new PluginRepository(
            Guid.NewGuid(), "ghcr.io/example/virtual-devices", "virtual-devices", null, isEnabled: true,
            PluginRepositoryProvider.Oci, administrator.Id, Now, ownerIndexId: stored.Id));
        db.SaveChanges();
        indexes.SyncIndexAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("the index host refused")));
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_failing_sync_of_the_declared_index_names_the_reason_after_the_repositories_were_handed_over()
    {
        var result = await SeedAsync(new DeclaredIndexes(official));

        result.Outcome.Should().Be(DemoSeedOutcome.PluginInstallFailed);
        result.Detail.Should().Contain("the index host refused");
        (await OwnerOfTheRepositoryAsync()).Should().Be(official.Id);
        await repositories.DidNotReceiveWithAnyArgs().InstallAsync(default, default, default!, default);
    }

    [Fact]
    public async Task A_failing_sync_of_a_stored_index_names_the_reason_and_leaves_the_repositories_where_they_are()
    {
        var result = await SeedAsync(Substitute.For<IFeatureConfig<IndexesConfig>>());

        result.Outcome.Should().Be(DemoSeedOutcome.PluginInstallFailed);
        result.Detail.Should().Contain("the index host refused");
        (await OwnerOfTheRepositoryAsync()).Should().Be(stored.Id);
        await repositories.DidNotReceiveWithAnyArgs().InstallAsync(default, default, default!, default);
    }

    private async Task<Guid?> OwnerOfTheRepositoryAsync() =>
        (await db.PluginRepositories.AsNoTracking().SingleAsync()).OwnerIndexId;

    private Task<DemoSeedResult> SeedAsync(IFeatureConfig<IndexesConfig> config)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var materialization = new ResourceIndexMaterializationService(
            db, new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())), clock,
            Substitute.For<IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance,
            TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend()));
        var seeder = new VirtualDevicesDemoContentSeeder(
            db, null!, null!, null!, indexes, config, new ManagedIndexRows(db, config, materialization, clock),
            repositories, null!, null!, null!, null!, HostRuntimeVersion.Current, null!, TimeProvider.System,
            NullLogger<VirtualDevicesDemoContentSeeder>.Instance);
        return seeder.SeedAsync(new DemoContentTarget(Guid.NewGuid(), administrator.Id, administrator.Id, false), CancellationToken.None);
    }
}
