using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginAbstractions;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.MultiReplicaPlugins;

[Collection("IntegrationTests")]
public sealed class PluginGrantCrossReplicaApiTests : IAsyncLifetime
{
    private const string PluginTypeId = "hello-world";
    private const string Version = "1.0.0";

    private static readonly TimeSpan Convergence = TimeSpan.FromSeconds(10);

    private readonly MultiReplicaTotpTestFixture fixture = new();
    private readonly string pluginRoots = Path.Combine(Path.GetTempPath(), $"reeve-xreplica-grants-{Guid.NewGuid():N}");
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private TotpReplicaApiFactory origin = null!;
    private TotpReplicaApiFactory? peer;
    private ConnectedDefaultPool? originPool;
    private ConnectedDefaultPool? peerPool;
    private GeneratedPoolToken defaultPoolToken = null!;
    private byte[] dllBytes = null!;

    public async ValueTask InitializeAsync()
    {
        await fixture.InitializeAsync();
        dllBytes = await File.ReadAllBytesAsync(
            HelloWorldManifest.DllPath);

        origin = CreateReplica("origin");
        _ = origin.Services;

        var (adminId, _) = await origin.SeedTestUserWithPasswordAsync(
            $"xreplica-grants-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, "XReplicaGrants!123");
        TestAuthHandler.UserId = adminId;
        await origin.SeedDefaultPoolAsync();
        defaultPoolToken = await ConnectedDefaultPool.SetTokenAsync(origin);
        originPool = await ConnectedDefaultPool.StartAsync(origin, defaultPoolToken);
    }

    public async ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        if (peerPool is not null)
        {
            await peerPool.DisposeAsync();
        }

        if (originPool is not null)
        {
            await originPool.DisposeAsync();
        }

        try { await origin.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        if (peer is not null)
        {
            try { await peer.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        }

        await fixture.DisposeAsync();
        try { Directory.Delete(pluginRoots, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task A_revoked_permission_reloads_the_peer_instance()
    {
        var instanceId = await StartPeerRunningTheInstanceAsync();
        var before = PeerPlugin(instanceId);
        before.Should().NotBeNull();
        PeerHoldsDevicesRead(instanceId).Should().BeTrue("the install granted the manifest's set");

        var revoke = await origin.CreateClient().PutAsJsonAsync(
            $"/api/plugins/types/{PluginTypeId}/permissions",
            new UpdatePluginPermissionsRequest([], [], []));
        revoke.StatusCode.Should().Be(HttpStatusCode.OK, await revoke.Content.ReadAsStringAsync());

        (await WaitUntilAsync(() => !PeerHoldsDevicesRead(instanceId) && PeerPlugin(instanceId) is { } now
            && !ReferenceEquals(now, before)))
            .Should().BeTrue("the peer's running instance must be rebuilt on the new grant, not keep the old one");
    }

    [Fact]
    public async Task After_a_revocation_is_acknowledged_the_peer_never_dispatches_into_the_old_instance()
    {
        var instanceId = await StartPeerRunningTheInstanceAsync();
        var before = PeerPlugin(instanceId);
        before.Should().NotBeNull();

        var revoke = await origin.CreateClient().PutAsJsonAsync(
            $"/api/plugins/types/{PluginTypeId}/permissions",
            new UpdatePluginPermissionsRequest([], [], []));
        revoke.StatusCode.Should().Be(HttpStatusCode.OK, await revoke.Content.ReadAsStringAsync());

        var answered = PeerPlugin(instanceId);
        (answered is null || !ReferenceEquals(answered, before)).Should().BeTrue(
            "the old instance is wired on a grant the peer's generation no longer holds");
    }

    [Fact]
    public async Task A_revocation_written_straight_to_the_row_reaches_the_peer()
    {
        var instanceId = await StartPeerRunningTheInstanceAsync();
        var before = PeerPlugin(instanceId);
        before.Should().NotBeNull();

        using (var scope = origin.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var updatedAt = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
            var grant = await db.PluginGrants.FirstAsync(g => g.PluginTypeId == PluginTypeId);
            grant.SetGrants([], [], [], updatedAt);
            await db.SaveChangesAsync();
        }

        (await WaitUntilAsync(() => !PeerHoldsDevicesRead(instanceId) && PeerPlugin(instanceId) is { } now
            && !ReferenceEquals(now, before)))
            .Should().BeTrue("the captured change becomes a plugin_grant generation the peer applies");
    }

    private async Task<Guid> StartPeerRunningTheInstanceAsync()
    {
        peer = CreateReplica("peer");
        _ = peer.Services;
        peerPool = await ConnectedDefaultPool.StartAsync(peer, defaultPoolToken);

        await InstallOnOriginAsync();
        (await WaitUntilAsync(() => Registry(peer).IsLoaded(PluginTypeId)))
            .Should().BeTrue("the plugin_type generation registers the type on the peer");

        var create = await origin.CreateClient().PostAsJsonAsync(
            "/api/plugins/instances",
            new CreatePluginInstanceRequest(PluginTypeId, "Cross-replica grant instance", IsEnabled: true,
                new Dictionary<string, string>()));
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        var instanceId = (await create.Content.ReadFromJsonAsync<PluginInstanceResponse>())!.Id;

        (await WaitUntilAsync(() => PeerPlugin(instanceId) is not null))
            .Should().BeTrue("a created instance must run on every replica that has its type");
        return instanceId;
    }

    private TotpReplicaApiFactory CreateReplica(string name)
    {
        var replica = new TotpReplicaApiFactory(fixture)
        {
            ConfigureReplicaServices = services =>
            {
                var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)
                    && d.ImplementationType == typeof(PluginInstanceRecoveryHostedService)).ToList();
                foreach (var descriptor in hosted)
                {
                    services.Remove(descriptor);
                }
            },
        };
        replica.GitHubHttpResponder = (request, _) => Task.FromResult(ArtifactResponse(request));
        replica.Settings["Workflow:Engine:ReplicaId"] = $"{name}-{Guid.NewGuid():N}";
        replica.Settings["Plugins:TypeCatchUpTimeout"] = "00:00:03";
        replica.Settings["Plugins:PluginsDirectory"] = Directory.CreateDirectory(Path.Combine(pluginRoots, name, "bundled")).FullName;
        replica.Settings["Plugins:CustomPluginsDirectory"] = Directory.CreateDirectory(Path.Combine(pluginRoots, name, "installed")).FullName;
        return replica;
    }

    private async Task InstallOnOriginAsync()
    {
        var sha256 = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();
        var repositoryId = Guid.NewGuid();
        using (var scope = origin.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
            db.PluginRepositories.Add(new PluginRepository(
                repositoryId, "octocat/xreplica-grants", "Cross-replica grant repo", null, true,
                PluginRepositoryProvider.GitHub, TestAuthHandler.UserId, now));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repositoryId, Version, now,
                HelloWorldManifest.Json(PluginTypeId, Version, sha256, [PluginPermissions.DevicesRead]),
                $"https://github.com/octocat/xreplica-grants/releases/download/v{Version}/{HelloWorldManifest.DllAssetName}",
                sha256, isYanked: false, now));
            await db.SaveChangesAsync();
        }

        var install = await origin.CreateClient().PostAsJsonAsync(
            $"/api/plugins/repositories/{repositoryId}/install",
            new InstallPluginFromRepositoryRequest(Version, "Cross-replica", IsEnabled: false,
                AcknowledgedAnomalies: ["unsigned_install"]));
        install.StatusCode.Should().Be(HttpStatusCode.Created, await install.Content.ReadAsStringAsync());
    }

    private HttpResponseMessage ArtifactResponse(HttpRequestMessage request)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new ByteArrayContent(dllBytes),
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return response;
    }

    private static PluginRegistry Registry(TotpReplicaApiFactory replica) =>
        replica.Services.GetRequiredService<PluginRegistry>();

    private bool PeerHoldsDevicesRead(Guid instanceId) =>
        ((IRunningPluginGrants)peer!.Services.GetRequiredService<PluginInstanceManager>())
            .RunningGrants()
            .Where(grant => grant.InstanceId == instanceId)
            .SelectMany(grant => grant.Grant.Effective.Codes)
            .Contains(PluginPermissions.DevicesRead);

    private IReevePlugin? PeerPlugin(Guid instanceId) =>
        peer!.Services.GetRequiredService<IPluginInstanceManager>().GetPlugin(instanceId);

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Convergence;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        return condition();
    }
}
