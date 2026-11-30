using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginMarketplaceDetailPaddedTypeIdTests : IDisposable
{
    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private readonly ReeveDbContext db;
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();

    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IPluginRepositoryService repoService = Substitute.For<IPluginRepositoryService>();

    public PluginMarketplaceDetailPaddedTypeIdTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);

        audit.WriteAsync(Arg.Any<Reeve.Application.Auditing.AuditEntry>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
    }

    public void Dispose() => db.Dispose();

    private PluginMarketplaceService CreateSut() =>
        new(db, authz, audit, new FixedClock(DateTimeOffset.UnixEpoch), repoService,
            NullLogger<PluginMarketplaceService>.Instance, Substitute.For<IActivePluginUpdates>(), workloadUpdateReview: null, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

    [Fact]
    public async Task Detail_lists_the_installed_instance_of_a_padded_release()
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, "acme.foo", "Acme Foo", isEnabled: true, DateTimeOffset.UnixEpoch));
        db.PluginRepositories.Add(new PluginRepository(repoId, "acme/foo", "Acme Foo", null, true,
            PluginRepositoryProvider.GitHub, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, "1.0.0", DateTimeOffset.UnixEpoch,
            """{"pluginTypeId":"  acme.foo  ","displayName":"Acme Foo"}""",
            "https://example.com/a.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var detail = await CreateSut().GetDetailAsync(actorId, repoId, CancellationToken.None);

        detail.Should().NotBeNull();
        detail!.InstalledInstances.Should().ContainSingle(
            "the padded manifest id and the trimmed instance id are the same plugin")
            .Which.PluginInstanceId.Should().Be(instanceId);
    }

    [Fact]
    public async Task Detail_lists_the_installed_instance_whose_type_id_differs_only_by_case()
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, "ACME.Foo", "Acme Foo", isEnabled: true, DateTimeOffset.UnixEpoch));
        db.PluginRepositories.Add(new PluginRepository(repoId, "acme/foo", "Acme Foo", null, true,
            PluginRepositoryProvider.GitHub, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, "1.0.0", DateTimeOffset.UnixEpoch,
            """{"pluginTypeId":"acme.foo","displayName":"Acme Foo"}""",
            "https://example.com/a.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var detail = await CreateSut().GetDetailAsync(actorId, repoId, CancellationToken.None);

        detail.Should().NotBeNull();
        detail!.InstalledInstances.Should().ContainSingle(
            "the registry treats the two spellings as one plugin type, so the page must too")
            .Which.PluginInstanceId.Should().Be(instanceId);
    }
}
