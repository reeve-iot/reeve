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
using Reeve.PluginAbstractions;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.MultiReplicaPlugins;

[Collection("IntegrationTests")]
public sealed class PluginInstanceCrossReplicaApiTests : IAsyncLifetime
{
    private const string FixtureDllAssetName = "HelloWorldPlugin.dll";

    private const string PluginTypeId = "hello-world";
    private const string Version = "1.0.0";

    private static readonly TimeSpan Convergence = TimeSpan.FromSeconds(10);

    private readonly MultiReplicaTotpTestFixture fixture = new();
    private readonly string pluginRoots = Path.Combine(Path.GetTempPath(), $"reeve-xreplica-plugins-{Guid.NewGuid():N}");
    private readonly InstallActivatorGate peerGate = new();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private TotpReplicaApiFactory origin = null!;
    private TotpReplicaApiFactory peer = null!;
    private byte[] dllBytes = null!;

    public async ValueTask InitializeAsync()
    {
        await fixture.InitializeAsync();
        dllBytes = await File.ReadAllBytesAsync(
            Path.Combine(AppContext.BaseDirectory, "Resources", "PluginRepository", FixtureDllAssetName));

        origin = CreateReplica("origin", gate: null);
        peer = CreateReplica("peer", peerGate);
        _ = origin.Services;
        _ = peer.Services;

        var (adminId, _) = await origin.SeedTestUserWithPasswordAsync(
            $"xreplica-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, "XReplicaAdmin!123");
        TestAuthHandler.UserId = adminId;
    }

    public async ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        peerGate.Release();
        try { await origin.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        try { await peer.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        await fixture.DisposeAsync();
        try { Directory.Delete(pluginRoots, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Create_on_a_peer_still_applying_the_install_waits_for_it_instead_of_answering_404()
    {
        peerGate.Hold();
        await InstallOnOriginAsync();
        await peerGate.WaitForCallAsync();

        var create = CreateInstanceAsync(peer, isEnabled: false);
        peerGate.Release();

        var response = await create;
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Create_on_a_peer_whose_first_apply_activated_nothing_loads_the_type_itself()
    {
        peerGate.DropNext();
        await InstallOnOriginAsync();
        await peerGate.WaitForCallAsync();
        Registry(peer).IsLoaded(PluginTypeId).Should().BeFalse("the generation's apply on the peer was dropped by the gate");

        var response = await CreateInstanceAsync(peer, isEnabled: false);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        Registry(peer).IsLoaded(PluginTypeId).Should().BeTrue();
    }

    [Fact]
    public async Task Create_on_a_peer_that_cannot_load_the_type_in_time_answers_503_and_creates_nothing()
    {
        peerGate.Hold();
        await InstallOnOriginAsync();
        await peerGate.WaitForCallAsync();

        var response = await CreateInstanceAsync(peer, isEnabled: false);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await response.Content.ReadAsStringAsync());
        response.Headers.RetryAfter.Should().NotBeNull("the same request succeeds once the type has loaded");
        using var scope = origin.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginInstances.Where(i => i.PluginTypeId == PluginTypeId).Should()
            .BeEmpty("a create the replica could not serve must leave nothing behind");
    }

    [Fact]
    public async Task A_peer_whose_first_apply_activated_nothing_registers_the_type_on_the_retry_with_no_further_write()
    {
        peerGate.DropNext();
        await InstallOnOriginAsync();
        await peerGate.WaitForCallAsync();

        (await WaitUntilAsync(() => Registry(peer).IsLoaded(PluginTypeId)))
            .Should().BeTrue("the generation's walk tries again after its backoff, and nothing else writes plugin_type");
    }

    [Fact]
    public async Task A_peer_whose_install_prepare_is_held_still_applies_the_next_plugin_type_write_and_never_registers_the_held_one()
    {
        peerGate.Hold();
        await InstallOnOriginAsync();
        await peerGate.WaitForCallAsync();
        var held = peer.Services.GetRequiredService<Reeve.Cluster.IClusterGenerations>().Current!.Head;

        var uninstall = await origin.CreateClient().DeleteAsync($"/api/plugins/types/{PluginTypeId}");
        uninstall.StatusCode.Should().Be(HttpStatusCode.NoContent, await uninstall.Content.ReadAsStringAsync());

        (await WaitUntilAsync(() => peer.Services.GetRequiredService<Reeve.Cluster.IClusterGenerations>().Current!.Head > held))
            .Should().BeTrue("a prepare that is blocked on the peer must not hold back the next generation it publishes");
        peerGate.Release();
        await Task.Delay(TimeSpan.FromSeconds(2));
        Registry(peer).IsLoaded(PluginTypeId).Should().BeFalse("the held install was superseded by the uninstall, so its commit is refused");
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
    public async Task An_instance_created_on_one_replica_runs_on_its_peer()
    {
        await InstallOnOriginAsync();
        (await WaitUntilAsync(() => Registry(peer).IsLoaded(PluginTypeId))).Should().BeTrue("the install broadcast registers the type on the peer");

        var instanceId = await CreateEnabledInstanceOnOriginAsync();

        (await WaitUntilAsync(() => Instances(peer).GetPlugin(instanceId) is not null))
            .Should().BeTrue("a created instance must run on every replica that has its type");
    }

    [Fact]
    public async Task An_instance_created_before_its_type_reached_the_peer_starts_there_once_it_does()
    {
        peerGate.Hold();
        await InstallOnOriginAsync();
        await peerGate.WaitForCallAsync();

        var instanceId = await CreateEnabledInstanceOnOriginAsync();
        (await WaitUntilAsync(() => Instances(peer).GetHealth(instanceId).Status == PluginHealthStatus.Faulted))
            .Should().BeTrue("the create's nudge reached a peer that could not start the instance yet");
        peerGate.Release();

        (await WaitUntilAsync(() => Instances(peer).GetPlugin(instanceId) is not null))
            .Should().BeTrue("activating the type on the peer must start its enabled instances, not only reload running ones");
    }

    [Fact]
    public async Task A_deleted_instance_stops_on_its_peer()
    {
        await InstallOnOriginAsync();
        (await WaitUntilAsync(() => Registry(peer).IsLoaded(PluginTypeId))).Should().BeTrue();
        var instanceId = await CreateEnabledInstanceOnOriginAsync();
        (await WaitUntilAsync(() => Instances(peer).GetPlugin(instanceId) is not null)).Should().BeTrue();

        var delete = await origin.CreateClient().DeleteAsync($"/api/plugins/instances/{instanceId}");
        delete.IsSuccessStatusCode.Should().BeTrue(await delete.Content.ReadAsStringAsync());

        (await WaitUntilAsync(() => Instances(peer).GetPlugin(instanceId) is null))
            .Should().BeTrue("a peer must not keep running an instance that no longer exists");
    }

    [Fact]
    public async Task An_uninstall_on_one_replica_removes_the_type_and_artifact_on_its_peer()
    {
        await InstallOnOriginAsync();
        (await WaitUntilAsync(() => Registry(peer).IsLoaded(PluginTypeId))).Should().BeTrue("the install reaches the peer first");
        var peerRoot = Path.Combine(pluginRoots, "peer", "installed");
        Directory.EnumerateFiles(peerRoot, InstalledPluginManifest.FileName, SearchOption.AllDirectories)
            .Should().NotBeEmpty("the peer holds its own copy of the artifact");

        var uninstall = await origin.CreateClient().DeleteAsync($"/api/plugins/types/{PluginTypeId}");
        uninstall.StatusCode.Should().Be(HttpStatusCode.NoContent, await uninstall.Content.ReadAsStringAsync());

        (await WaitUntilAsync(() => !Registry(peer).IsLoaded(PluginTypeId)))
            .Should().BeTrue("a peer must not keep resolving an uninstalled type");
        (await WaitUntilAsync(() => !Directory.EnumerateFiles(peerRoot, InstalledPluginManifest.FileName, SearchOption.AllDirectories).Any()))
            .Should().BeTrue("the peer removes its own artifact so a restart does not register the type again");
    }

    private TotpReplicaApiFactory CreateReplica(string name, InstallActivatorGate? gate)
    {
        var replica = new TotpReplicaApiFactory(fixture)
        {
            ConfigureReplicaServices = services =>
            {
                var sweep = services.Where(d => d.ServiceType == typeof(IHostedService)
                    && d.ImplementationType == typeof(PluginInstanceRecoveryHostedService)).ToList();
                foreach (var descriptor in sweep)
                    services.Remove(descriptor);

                if (gate is not null)
                {
                    services.RemoveAll<IPluginInstallActivator>();
                    services.AddSingleton<IPluginInstallActivator>(sp =>
                        new GatedInstallActivator(sp.GetRequiredService<WasmHotInstaller>(), gate));
                }
            },
        };
        replica.GitHubHttpResponder = (request, _) => Task.FromResult(ArtifactResponse(request));
        replica.Settings["Workflow:Engine:ReplicaId"] = $"{name}-{Guid.NewGuid():N}";
        replica.Settings["Plugins:TypeCatchUpTimeout"] = "00:00:03";
        replica.Settings["Plugins:TypeCatchUpRetryDelay"] = "00:00:01";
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
                repositoryId, "octocat/xreplica", "Cross-replica repo", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, now));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repositoryId, Version, now,
                JsonSerializer.Serialize(new
                {
                    pluginTypeId = PluginTypeId,
                    version = Version,
                    displayName = "Hello World Plugin",
                    dllAssetName = FixtureDllAssetName,
                    sha256,
                }),
                $"https://github.com/octocat/xreplica/releases/download/v{Version}/{FixtureDllAssetName}",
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

    private async Task<Guid> CreateEnabledInstanceOnOriginAsync()
    {
        var response = await CreateInstanceAsync(origin, isEnabled: true);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var created = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        (await WaitUntilAsync(() => Instances(origin).GetPlugin(created!.Id) is not null))
            .Should().BeTrue("the replica that created the instance starts it through its own generation, like every peer");
        return created!.Id;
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

internal sealed class InstallActivatorGate
{
    private readonly TaskCompletionSource called = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource open = CompletedSource();
    private int dropNext;

    public void Hold() => open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release() => open.TrySetResult();

    public void DropNext() => Interlocked.Exchange(ref dropNext, 1);

    public Task WaitForCallAsync() => called.Task.WaitAsync(TimeSpan.FromSeconds(30));

    public async Task<bool> EnterAsync(CancellationToken cancellationToken)
    {
        called.TrySetResult();
        if (Interlocked.Exchange(ref dropNext, 0) == 1)
            return false;

        await open.Task.WaitAsync(cancellationToken);
        return true;
    }

    private static TaskCompletionSource CompletedSource()
    {
        var source = new TaskCompletionSource();
        source.SetResult();
        return source;
    }
}

internal sealed class GatedInstallActivator(IPluginInstallActivator inner, InstallActivatorGate gate) : IPluginInstallActivator
{
    public async Task<Reeve.Infrastructure.Plugins.Runtime.ActivationOutcome> EnsureLocalAndActivateAsync(
        PluginInstallEvent installEvent, CancellationToken cancellationToken)
    {
        if (await gate.EnterAsync(cancellationToken))
            return await inner.EnsureLocalAndActivateAsync(installEvent, cancellationToken);

        return Reeve.Infrastructure.Plugins.Runtime.ActivationOutcome.Ran(installEvent.Version, [], null, stopping: false);
    }

    public async Task<Reeve.Infrastructure.Plugins.Runtime.ActivationOutcome> EnsureLocalAndActivateAsync(
        PluginInstallEvent installEvent, RegistryCommit commit, CancellationToken cancellationToken)
    {
        if (await gate.EnterAsync(cancellationToken))
            return await inner.EnsureLocalAndActivateAsync(installEvent, commit, cancellationToken);

        return Reeve.Infrastructure.Plugins.Runtime.ActivationOutcome.Ran(installEvent.Version, [], null, stopping: false);
    }
}
