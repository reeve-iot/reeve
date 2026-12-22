using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
public sealed class PluginInstanceCrossReplicaApiTests : IAsyncLifetime
{
    private const string PluginTypeId = "hello-world";
    private const string Version = "1.0.0";
    private const string StubTypeId = "xreplica-stub-instances";

    private static readonly TimeSpan Convergence = TimeSpan.FromSeconds(10);

    private readonly MultiReplicaTotpTestFixture fixture = new();
    private readonly string pluginRoots = Path.Combine(Path.GetTempPath(), $"reeve-xreplica-plugins-{Guid.NewGuid():N}");
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private TotpReplicaApiFactory origin = null!;
    private TotpReplicaApiFactory peer = null!;
    private HostedDefaultSilo? originPool;
    private byte[] dllBytes = null!;

    public async ValueTask InitializeAsync()
    {
        await fixture.InitializeAsync();
        dllBytes = await File.ReadAllBytesAsync(
            HelloWorldManifest.DllPath);

        origin = CreateReplica("origin");
        peer = CreateReplica("peer");
        _ = origin.Services;
        _ = peer.Services;

        var (adminId, _) = await origin.SeedTestUserWithPasswordAsync(
            $"xreplica-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, "XReplicaAdmin!123");
        TestAuthHandler.UserId = adminId;
        await origin.SeedDefaultPoolAsync();
        originPool = await HostedDefaultSilo.StartAsync(origin, () => Task.CompletedTask);
    }

    public async ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        if (originPool is not null)
        {
            await originPool.DisposeAsync();
        }

        try { await origin.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        try { await peer.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        await fixture.DisposeAsync();
        try { Directory.Delete(pluginRoots, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task A_type_installed_on_one_replica_can_be_used_on_a_peer_that_has_no_file_of_it()
    {
        await InstallOnOriginAsync();

        var response = await CreateInstanceAsync(peer, isEnabled: false);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        Registry(peer).IsLoaded(PluginTypeId).Should().BeTrue();
        Directory.EnumerateFiles(Path.Combine(pluginRoots, "peer"), "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task An_uninstall_on_one_replica_withdraws_the_type_on_its_peer()
    {
        await InstallOnOriginAsync();
        (await WaitUntilAsync(() => Registry(peer).IsLoaded(PluginTypeId))).Should().BeTrue();

        var uninstall = await origin.CreateClient().DeleteAsync($"/api/plugins/types/{PluginTypeId}");
        uninstall.StatusCode.Should().Be(HttpStatusCode.NoContent, await uninstall.Content.ReadAsStringAsync());

        (await WaitUntilAsync(() => !Registry(peer).IsLoaded(PluginTypeId))).Should().BeTrue();
    }

    [Fact]
    public async Task Create_of_a_type_nothing_installed_is_still_404_on_a_peer()
    {
        var response = await peer.CreateClient().PostAsJsonAsync(
            "/api/plugins/instances",
            new CreatePluginInstanceRequest("never-installed", "Nothing", IsEnabled: false, new Dictionary<string, string>()));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_deleted_instance_of_an_in_process_type_stops_on_its_peer()
    {
        CrossReplicaStubFactory.RegisterOn(origin.Services, StubTypeId);
        CrossReplicaStubFactory.RegisterOn(peer.Services, StubTypeId);
        var create = await origin.CreateClient().PostAsJsonAsync(
            "/api/plugins/instances",
            new CreatePluginInstanceRequest(StubTypeId, "Cross-replica stub instance", IsEnabled: true, new Dictionary<string, string>()));
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        var instanceId = (await create.Content.ReadFromJsonAsync<PluginInstanceResponse>())!.Id;
        (await WaitUntilAsync(() => Instances(peer).GetPlugin(instanceId) is not null)).Should().BeTrue();

        var delete = await origin.CreateClient().DeleteAsync($"/api/plugins/instances/{instanceId}");
        delete.IsSuccessStatusCode.Should().BeTrue(await delete.Content.ReadAsStringAsync());

        (await WaitUntilAsync(() => Instances(peer).GetPlugin(instanceId) is null))
            .Should().BeTrue("a peer must not keep running an instance that no longer exists");
    }

    private TotpReplicaApiFactory CreateReplica(string name)
    {
        var replica = new TotpReplicaApiFactory(fixture)
        {
            ConfigureReplicaServices = services =>
            {
                var sweep = services.Where(d => d.ServiceType == typeof(IHostedService)
                    && d.ImplementationType == typeof(PluginInstanceRecoveryHostedService)).ToList();
                foreach (var descriptor in sweep)
                    services.Remove(descriptor);
            },
        };
        replica.GitHubHttpResponder = (request, _) => Task.FromResult(ArtifactResponse(request));
        replica.Settings["Workflow:Engine:ReplicaId"] = $"{name}-{Guid.NewGuid():N}";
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
                repositoryId, "octocat/xreplica", "Cross-replica repo", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, now));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repositoryId, Version, now,
                HelloWorldManifest.Json(PluginTypeId, Version, sha256),
                $"https://github.com/octocat/xreplica/releases/download/v{Version}/{HelloWorldManifest.DllAssetName}",
                sha256, isYanked: false, now));
            await db.SaveChangesAsync();
        }

        var install = await origin.CreateClient().PostAsJsonAsync(
            $"/api/plugins/repositories/{repositoryId}/install",
            new InstallPluginFromRepositoryRequest(Version, "Cross-replica", IsEnabled: false,
                AcknowledgedAnomalies: ["unsigned_install"]));
        install.StatusCode.Should().Be(HttpStatusCode.Created, await install.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> CreateInstanceAsync(TotpReplicaApiFactory replica, bool isEnabled) =>
        replica.CreateClient().PostAsJsonAsync(
            "/api/plugins/instances",
            new CreatePluginInstanceRequest(PluginTypeId, "Cross-replica instance", isEnabled, new Dictionary<string, string>()));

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

    private static IPluginInstanceManager Instances(TotpReplicaApiFactory replica) =>
        replica.Services.GetRequiredService<IPluginInstanceManager>();

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Convergence;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        return condition();
    }
}
