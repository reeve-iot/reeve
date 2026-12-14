using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.MultiReplicaPlugins;

[Collection("IntegrationTests")]
public sealed class PluginInstanceRowCrossReplicaApiTests : IAsyncLifetime
{
    private const string PluginTypeId = "hello-world";
    private const string Version = "1.0.0";

    private const string ConfigField = "greeting";
    private const string InitialValue = "hello";
    private const string EditedValue = "goodbye";

    private static readonly TimeSpan Convergence = TimeSpan.FromSeconds(15);

    private readonly MultiReplicaTotpTestFixture fixture = new();
    private readonly string pluginRoots = Path.Combine(Path.GetTempPath(), $"reeve-xreplica-rows-{Guid.NewGuid():N}");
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
            $"xreplica-rows-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, "XReplicaRows!123");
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
    public async Task A_disable_stops_the_peer_copy()
    {
        var instanceId = await StartPeerRunningTheInstanceAsync();

        var disable = await origin.CreateClient().PutAsJsonAsync(
            $"/api/plugins/instances/{instanceId}/enabled", new SetPluginInstanceEnabledRequest(false));
        disable.StatusCode.Should().Be(HttpStatusCode.OK, await disable.Content.ReadAsStringAsync());

        (await WaitUntilAsync(() => !Instances(peer!).IsInstanceRunning(instanceId)))
            .Should().BeTrue("the peer's copy follows the disabled row");
        Instances(peer!).GetHealthSnapshot(instanceId).CurrentHealth.Should().Be(PluginHealthStatus.Unknown);
    }

    [Fact]
    public async Task After_a_disable_is_acknowledged_the_peer_answers_not_running_before_its_stop_completes()
    {
        var instanceId = await StartPeerRunningTheInstanceAsync();

        var disable = await origin.CreateClient().PutAsJsonAsync(
            $"/api/plugins/instances/{instanceId}/enabled", new SetPluginInstanceEnabledRequest(false));
        disable.StatusCode.Should().Be(HttpStatusCode.OK, await disable.Content.ReadAsStringAsync());

        PluginOf(instanceId).Should().BeNull("the peer serves the generation that holds the disabled row");
    }

    [Fact]
    public async Task A_delete_stops_and_forgets_the_peer_copy()
    {
        var instanceId = await StartPeerRunningTheInstanceAsync();

        var delete = await origin.CreateClient().DeleteAsync($"/api/plugins/instances/{instanceId}");
        delete.IsSuccessStatusCode.Should().BeTrue(await delete.Content.ReadAsStringAsync());

        (await WaitUntilAsync(() => !Instances(peer!).IsInstanceRunning(instanceId)))
            .Should().BeTrue("the peer stops the instance whose row is gone");
        Instances(peer!).GetLoadedPlugin(instanceId).Should().BeNull();
    }

    [Fact]
    public async Task A_config_edit_restarts_the_peer_copy_once()
    {
        var instanceId = await StartPeerRunningTheInstanceAsync();
        var before = PluginOf(instanceId);
        var restarts = Restarts(instanceId);

        var edit = await EditConfigAsync(instanceId, EditedValue);
        edit.StatusCode.Should().Be(HttpStatusCode.OK, await edit.Content.ReadAsStringAsync());

        (await WaitUntilAsync(() => PluginOf(instanceId) is { } now && !ReferenceEquals(now, before)))
            .Should().BeTrue("the peer restarts a copy left on an older revision than the row holds");
        var row = RowRevision(instanceId);
        row.Should().Be(1, "the edit is the row's only writer");
        (await WaitUntilAsync(() => RunningRevision(instanceId) == row))
            .Should().BeTrue("the rebuilt copy names the row's revision, so it started from the edited row");

        await WaitForPeerToApplyALaterGenerationAsync();
        Restarts(instanceId).Should().Be(restarts + 1, "the row moved once, so the copy is rebuilt once");
    }

    [Fact]
    public async Task A_plugin_writing_its_own_config_is_not_restarted_on_the_peer()
    {
        var instanceId = await StartPeerRunningTheInstanceAsync();
        var before = PluginOf(instanceId);
        var restarts = Restarts(instanceId);

        using (var scope = origin.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IIntegrationSettingsStore>();
            var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
            await store.SaveInstanceConfigAsync(
                instanceId,
                new Dictionary<string, string> { [ConfigField] = "persisted by the plugin" },
                sensitiveFieldNames: null,
                now,
                CancellationToken.None);
            (await store.GetInstanceConfigAsync(instanceId, CancellationToken.None))[ConfigField]
                .Should().Be("persisted by the plugin", "the write has to land for this to say anything");
        }

        await WaitForPeerToApplyALaterGenerationAsync();
        PluginOf(instanceId).Should().BeSameAs(before);
        Restarts(instanceId).Should().Be(restarts, "a plugin's own write advances no revision");
    }

    [Fact]
    public async Task An_unchanged_row_survives_a_later_generation()
    {
        var instanceId = await StartPeerRunningTheInstanceAsync();
        var before = PluginOf(instanceId);
        var restarts = Restarts(instanceId);

        await WaitForPeerToApplyALaterGenerationAsync();

        PluginOf(instanceId).Should().BeSameAs(before, "an unchanged row keeps the running instance");
        Restarts(instanceId).Should().Be(restarts);
    }

    private async Task WaitForPeerToApplyALaterGenerationAsync()
    {
        var other = await CreateInstanceAsync($"Later generation {Guid.NewGuid():N}");
        (await WaitUntilAsync(() => PluginOf(other) is not null))
            .Should().BeTrue("the peer applies each plugin_instance generation in turn");
    }

    private Task<HttpResponseMessage> EditConfigAsync(Guid instanceId, string value) =>
        origin.CreateClient().PutAsJsonAsync(
            $"/api/plugins/instances/{instanceId}",
            new UpdatePluginInstanceRequest(
                "Cross-replica row instance",
                IsEnabled: true,
                new Dictionary<string, string> { [ConfigField] = value }));

    private async Task<Guid> StartPeerRunningTheInstanceAsync()
    {
        peer = CreateReplica("peer");
        _ = peer.Services;
        peerPool = await ConnectedDefaultPool.StartAsync(peer, defaultPoolToken);

        await InstallOnOriginAsync();
        (await WaitUntilAsync(() => Registry(peer).IsLoaded(PluginTypeId)))
            .Should().BeTrue("the plugin_type generation registers the type on the peer");

        var instanceId = await CreateInstanceAsync("Cross-replica row instance");
        (await WaitUntilAsync(() => PluginOf(instanceId) is not null))
            .Should().BeTrue("a created instance must run on every replica that has its type");
        return instanceId;
    }

    private async Task<Guid> CreateInstanceAsync(string name)
    {
        var create = await origin.CreateClient().PostAsJsonAsync(
            "/api/plugins/instances",
            new CreatePluginInstanceRequest(PluginTypeId, name, IsEnabled: true,
                new Dictionary<string, string> { [ConfigField] = InitialValue }));
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        return (await create.Content.ReadFromJsonAsync<PluginInstanceResponse>())!.Id;
    }

    private TotpReplicaApiFactory CreateReplica(string name)
    {
        var replica = new TotpReplicaApiFactory(fixture)
        {
            ConfigureReplicaServices = services =>
            {
                services.RemoveAll<PluginRegistry>();
                services.AddSingleton<PluginRegistry>(sp =>
                {
                    var loaded = sp.GetRequiredService<NativePluginBoot>();
                    var instanceless = new HashSet<string>(
                        loaded.InstancelessPluginTypeIds, StringComparer.OrdinalIgnoreCase);
                    instanceless.UnionWith(PluginRegistry.BuiltInInstancelessPluginTypeIds);
                    return new PluginRegistry(
                        loaded.Factories,
                        loaded.MatcherIndex,
                        instanceless,
                        sp.GetRequiredService<ILoggerFactory>().CreateLogger<PluginRegistry>(),
                        sp.GetRequiredService<NativeBootLedger>().FactoryVersions);
                });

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
                repositoryId, "octocat/xreplica-rows", "Cross-replica rows repo", null, true,
                PluginRepositoryProvider.GitHub, TestAuthHandler.UserId, now));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repositoryId, Version, now,
                HelloWorldManifest.Json(PluginTypeId, Version, sha256),
                $"https://github.com/octocat/xreplica-rows/releases/download/v{Version}/{HelloWorldManifest.DllAssetName}",
                sha256, isYanked: false, now));
            await db.SaveChangesAsync();
        }

        var install = await origin.CreateClient().PostAsJsonAsync(
            $"/api/plugins/repositories/{repositoryId}/install",
            new InstallPluginFromRepositoryRequest(Version, "Cross-replica rows", IsEnabled: false,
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

    private static IPluginInstanceManager Instances(TotpReplicaApiFactory replica) =>
        replica.Services.GetRequiredService<IPluginInstanceManager>();

    private IReevePlugin? PluginOf(Guid instanceId) =>
        peer is null ? null : Instances(peer).GetPlugin(instanceId);

    private int Restarts(Guid instanceId) =>
        peer is null ? 0 : Instances(peer).GetHealthSnapshot(instanceId).RestartCount;

    private long RunningRevision(Guid instanceId) =>
        ((IRunningPluginInstances)Instances(peer!)).RunningRevisions()
            .Where(running => running.InstanceId == instanceId)
            .Select(running => running.ConfigRevision)
            .SingleOrDefault();

    private long RowRevision(Guid instanceId)
    {
        using var scope = origin.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return db.PluginInstances.AsNoTracking()
            .Where(instance => instance.Id == instanceId)
            .Select(instance => instance.ConfigRevision)
            .Single();
    }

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
