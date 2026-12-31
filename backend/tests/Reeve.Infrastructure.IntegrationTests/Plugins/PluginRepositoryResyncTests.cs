using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Workloads.Abstractions.Update;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginRepositoryResyncTests
{
    private static readonly string Manifest = $$"""
        {
          "pluginTypeId": "matter",
          "version": "1.0.0",
          "displayName": "Matter",
          "dllAssetName": "Matter.dll",
          "declared": {{PluginFixtureEntry.DeclaredSection}},
          "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1"
        }
        """;

    [Theory]
    [InlineData(PluginRepositoryProvider.GitHub, "acme/matter")]
    [InlineData(PluginRepositoryProvider.Oci, "registry.example/reeve/matter")]
    public async Task A_second_sync_of_an_unchanged_repository_leaves_the_release_row_untouched(
        PluginRepositoryProvider provider, string slug)
    {
        var actorId = Guid.NewGuid();
        var repositoryId = Guid.NewGuid();
        await using var db = await TestDbContextFactory.CreateAsync($"plugin_resync_{Guid.NewGuid():n}");
        await db.SeedUserAsync(actorId);
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, slug, "Matter", null, true, provider, actorId, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        await SyncAsync(db, repositoryId, actorId);
        var first = await RowVersionAsync(db);
        await SyncAsync(db, repositoryId, actorId);

        (await RowVersionAsync(db)).Should().Be(first);
        (await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == repositoryId)).LastSyncError.Should().BeNull();
    }

    private static async Task SyncAsync(ReeveDbContext db, Guid repositoryId, Guid actorId)
    {
        db.ChangeTracker.Clear();
        var registry = Substitute.For<IOciArtifactClient>();
        registry.ListTagsAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(["1.0.0"]);
        registry.GetPluginDescriptorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new OciPluginDescriptor(
                Encoding.UTF8.GetBytes(Manifest), "application/json", $"sha256:{new string('1', 64)}",
                "application/vnd.reeve.plugin.layer.v1.tar", $"sha256:{new string('2', 64)}"));
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new GitHub()) { BaseAddress = new Uri("https://api.github.com") });
        var service = PluginRepositoryServiceUpdateCohortTests.Service(
            db, Substitute.For<IWorkloadUpdateInitiator>(), Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            ociClient: registry, httpFactory: http);

        await service.SyncInternalAsync(repositoryId, actorId, CancellationToken.None);
    }

    private static Task<string> RowVersionAsync(ReeveDbContext db) =>
        db.Database
            .SqlQueryRaw<string>("SELECT xmin::text AS \"Value\" FROM integration.plugin_repository_releases")
            .SingleAsync();

    private sealed class GitHub : HttpMessageHandler
    {
        private const string Releases = """
            [{"tag_name":"v1.0.0","published_at":"2026-05-01T00:00:00Z","assets":[
              {"name":"reeve-plugin.json","url":"https://api.github.com/assets/1"},
              {"name":"Matter.dll","url":"https://api.github.com/assets/2"}]}]
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/releases", StringComparison.Ordinal) ? Releases : Manifest),
            });
    }
}
