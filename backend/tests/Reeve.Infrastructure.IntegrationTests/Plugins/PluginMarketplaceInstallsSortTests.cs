using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginMarketplaceInstallsSortTests
{
    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    [Fact]
    public async Task Installs_sort_lists_installed_plugins_first_then_by_install_count()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var actorId = Guid.NewGuid();
        var ids = new Dictionary<string, Guid>();
        foreach (var name in new[] { "popular-new", "mine-small", "mine-big", "popular-mid" })
        {
            var repoId = Guid.NewGuid();
            ids[name] = repoId;
            var slug = $"octocat/{name}";
            db.PluginRepositories.Add(new PluginRepository(repoId, slug, slug, null, true,
                PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
            var manifest = $"{{\"pluginTypeId\":\"{name}\",\"displayName\":\"{name}\",\"capabilities\":[\"lighting\"]}}";
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, "1.0.0",
                DateTimeOffset.UnixEpoch, manifest, "https://example.com/a.dll", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        }
        db.PluginInstallCounts.AddRange(
            new PluginInstallCount(ids["popular-new"], "1.0.0", 900),
            new PluginInstallCount(ids["popular-mid"], "1.0.0", 500),
            new PluginInstallCount(ids["mine-small"], "1.0.0", 3),
            new PluginInstallCount(ids["mine-big"], "1.0.0", 40));
        foreach (var name in new[] { "mine-small", "mine-big" })
            db.PluginInstallations.Add(new PluginInstallation(
                ids[name], name, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var authz = Substitute.For<IAuthorizationService>();
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));
        var service = new PluginMarketplaceService(
            db,
            authz,
            Substitute.For<IAuditWriter>(),
            new FixedClock(DateTimeOffset.UnixEpoch),
            Substitute.For<IPluginRepositoryService>(),
            NullLogger<PluginMarketplaceService>.Instance,
            Substitute.For<IActivePluginUpdates>(),
            workloadUpdateReview: null, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

        var page = await service.SearchAsync(actorId, null, Array.Empty<string>(), null,
            PluginMarketplaceSort.Installs, 1, 20, CancellationToken.None);

        page.Items.Select(i => i.Slug).Should().Equal(
            "octocat/mine-big", "octocat/mine-small", "octocat/popular-new", "octocat/popular-mid");
    }
}
