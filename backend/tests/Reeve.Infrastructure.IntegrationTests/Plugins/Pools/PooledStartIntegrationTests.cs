using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using NSubstitute;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class PooledStartIntegrationTests : PluginInstanceManagerExitTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string FixtureName = "PluginForPool/PluginForPool";
    private const string InstalledVersion = "1.0.0";
    private const string StoredSecret = "stored-secret-value";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly CapturingPoolLauncher launcher = new();
    private readonly PooledInstances instances = new();
    private readonly PoolHostFakes fakes = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private DefaultPoolSupervisor? supervisor;
    private PluginInstanceManager? first;
    private PluginInstanceManager? second;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var manager in new[] { first, second }.OfType<PluginInstanceManager>())
            {
                await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
            }

            if (supervisor is not null)
            {
                await Guarded(supervisor.StopAsync(CancellationToken.None), "the supervisor to stop the pool process");
            }
        }
        finally
        {
            await launcher.KillAllAndWaitAsync();
            supervisor?.Dispose();
            foreach (var probe in probes)
            {
                probe.Dispose();
            }
        }
    }

    [Fact]
    public async Task A_listed_type_is_described_by_the_pool_stored_and_started_with_its_sensitive_field()
    {
        var probe = NewProbe();
        var firstInstance = AddPoolInstance(probe);
        var secondProbe = NewProbe();
        var secondInstance = AddPoolInstance(secondProbe);
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(fakes.Host);
        supervisor = NewSupervisor();
        await supervisor.StartAsync(CancellationToken.None);
        first = NewManager(pooledTypes: NewTypes());

        var started = await first.StartInstanceWithResultAsync(firstInstance, CancellationToken.None).WaitAsync(HangGuard);
        await probe.WaitForLineAsync(StoredSecret);
        var rows = await DescriptorRowsAsync();

        started.Should().BeOfType<CallResult.Ok>();
        rows.Should().ContainSingle();
        rows[0].PluginTypeId.Should().Be(FixtureTypeId);
        rows[0].AssemblySha256.Should().Be(await PluginAssemblyShaHasher.ComputeAsync(FixtureDll(FixtureName), CancellationToken.None));
        rows[0].Build.Should().Be(PoolBuild.Current);
        System.Text.Json.JsonSerializer.Deserialize(rows[0].DescriptorJson, PoolPluginJson.Default.PluginTypeDescriptor)!
            .ConfigurationSchema.Single(field => field.Name == "token").Sensitive.Should().BeTrue();
        first.IsInstanceRunning(firstInstance).Should().BeTrue();

        second = NewManager(pooledTypes: NewTypes());
        var secondStarted = await second.StartInstanceWithResultAsync(secondInstance, CancellationToken.None).WaitAsync(HangGuard);
        await secondProbe.WaitForLineAsync(StoredSecret);

        secondStarted.Should().BeOfType<CallResult.Ok>();
        (await DescriptorRowsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task The_descriptor_is_stored_before_the_instance_is_created_in_the_pool()
    {
        var probe = NewProbe();
        var instance = AddPoolInstance(probe);
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(fakes.Host);
        supervisor = NewSupervisor();
        await supervisor.StartAsync(CancellationToken.None);
        var saves = new List<bool>();
        first = NewManager(pooledTypes: NewTypes(store => new CreatedBeforeSaveRecorder(store, probe, saves)));

        var started = await first.StartInstanceWithResultAsync(instance, CancellationToken.None).WaitAsync(HangGuard);
        await probe.WaitForLineAsync(StoredSecret);

        started.Should().BeOfType<CallResult.Ok>();
        saves.Should().Equal(false);
        (await DescriptorRowsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_config_change_restarts_the_instance_in_the_pool_with_the_stored_config()
    {
        var firstProbe = NewProbe();
        var instance = AddPoolInstance(firstProbe);
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(fakes.Host);
        supervisor = NewSupervisor();
        await supervisor.StartAsync(CancellationToken.None);
        first = NewManager(pooledTypes: NewTypes());
        RequireOk(await first.StartInstanceWithResultAsync(instance, CancellationToken.None).WaitAsync(HangGuard));
        await firstProbe.WaitForLineAsync("creating");
        var secondProbe = NewProbe();
        await ReplaceConfigAsync(instance, secondProbe);

        await first.RestartInstanceAsync(instance, CancellationToken.None).WaitAsync(HangGuard);

        await secondProbe.WaitForLineAsync("creating");
        await secondProbe.WaitForLineAsync(StoredSecret);
        firstProbe.Lines().Should().ContainInOrder("creating", "stopped", "disposed");
        first.IsInstanceRunning(instance).Should().BeTrue();
        instances.BoundTo((await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard)).ReplicaId).Should().Equal(instance);
    }

    private static async Task Guarded(Task waited, string waitedFor)
    {
        try
        {
            await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The integration rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
        }
    }

    private ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private Guid AddPoolInstance(ProbeFile probe)
    {
        if (!_db.PluginInstallations.Any(installation => installation.PluginTypeId == FixtureTypeId))
        {
            Install(InstalledVersion, FixtureName, FixtureTypeId);
            _db.PluginInstallations.Add(new PluginInstallation(
                Guid.NewGuid(), FixtureTypeId, InstalledVersion, Guid.NewGuid(), DateTimeOffset.UtcNow));
        }

        var id = Guid.NewGuid();
        _db.PluginInstances.Add(new PluginInstance(id, FixtureTypeId, "Instance", true, DateTimeOffset.UtcNow));
        var protector = TestDbContextFactory.DataProtectionProvider.CreateProtector("Reeve.Integrations.Settings");
        var config = new Dictionary<string, string>
        {
            ["probe"] = probe.Path,
            ["echo"] = "token",
            ["token"] = "enc:" + protector.Protect(StoredSecret),
        };
        _db.IntegrationSettings.Add(new IntegrationSetting(
            Guid.NewGuid(), id.ToString("N"), "settings", System.Text.Json.JsonSerializer.Serialize(config), DateTimeOffset.UtcNow));
        _db.SaveChanges();
        return id;
    }

    private DefaultPoolSupervisor NewSupervisor() => new(
        launcher,
        Options.Create(new PluginPoolsOptions
        {
            Default = { HostPath = Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"), RestartDelay = TimeSpan.FromMilliseconds(100) },
        }),
        TimeProvider.System,
        NullLoggerFactory.Instance,
        [new BaselineHostEndpoints(new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance))],
        new TestHostApplicationLifetime());

    private static readonly PoolEgressAccess NoGates = NewEgressAccess();

    private static PoolEgressAccess NewEgressAccess()
    {
        var options = Options.Create(new SsrfGuardOptions());
        var grants = new PoolEgressGrants(NullLogger<PoolEgressGrants>.Instance);
        var guard = new SsrfGuard(options, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);
        var proxy = new PoolEgressProxy(grants, guard, options, TimeProvider.System, NullLogger<PoolEgressProxy>.Instance);
        return new PoolEgressAccess(grants, proxy, options);
    }

    private async Task ReplaceConfigAsync(Guid instanceId, ProbeFile probe)
    {
        await using var db = TestDbContextFactory.Create(_databaseName, ensureFresh: false);
        var key = instanceId.ToString("N");
        db.IntegrationSettings.RemoveRange(db.IntegrationSettings.Where(setting => setting.IntegrationKey == key));
        var protector = TestDbContextFactory.DataProtectionProvider.CreateProtector("Reeve.Integrations.Settings");
        var config = new Dictionary<string, string>
        {
            ["probe"] = probe.Path,
            ["echo"] = "token",
            ["token"] = "enc:" + protector.Protect(StoredSecret),
        };
        db.IntegrationSettings.Add(new IntegrationSetting(
            Guid.NewGuid(), key, "settings", System.Text.Json.JsonSerializer.Serialize(config), DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private PooledPluginTypes NewTypes(Func<IPluginTypeDescriptorStore, IPluginTypeDescriptorStore>? wrapStore = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(_databaseName))
            .UseTimescaleDb());
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        IPluginTypeDescriptorStore store = new PluginTypeDescriptorStore(scopes, TimeProvider.System, NullLogger<PluginTypeDescriptorStore>.Instance);
        return new PooledPluginTypes(
            wrapStore is null ? store : wrapStore(store),
            supervisor!,
            new PoolCalls(() => supervisor!),
            instances,
            TimeProvider.System,
            Options.Create(new PluginPoolsOptions { Default = { Types = [FixtureTypeId] } }),
            NoGates);
    }

    private static void RequireOk(CallResult result) => result.Should().BeOfType<CallResult.Ok>();

    private async Task<List<PluginTypeDescriptorRecord>> DescriptorRowsAsync()
    {
        await using var db = TestDbContextFactory.Create(_databaseName, ensureFresh: false);
        return await db.PluginTypeDescriptorRecords.AsNoTracking().ToListAsync();
    }

    private sealed class CreatedBeforeSaveRecorder(IPluginTypeDescriptorStore inner, ProbeFile probe, List<bool> saves) : IPluginTypeDescriptorStore
    {
        public Task<PluginTypeDescriptor?> FindAsync(string poolId, string pluginTypeId, string assemblySha256, CancellationToken cancellationToken) =>
            inner.FindAsync(poolId, pluginTypeId, assemblySha256, cancellationToken);

        public Task SaveAsync(string poolId, PluginTypeDescriptor descriptor, string assemblySha256, CancellationToken cancellationToken)
        {
            saves.Add(probe.Lines().Contains("creating"));
            return inner.SaveAsync(poolId, descriptor, assemblySha256, cancellationToken);
        }
    }
}
