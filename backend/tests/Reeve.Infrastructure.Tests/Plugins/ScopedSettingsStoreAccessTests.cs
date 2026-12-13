using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ScopedSettingsStoreAccessTests
{
    private static readonly Guid OwnInstance = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid SiblingInstance = Guid.Parse("11111111-1111-1111-1111-1111111111aa");
    private static readonly Guid ForeignInstance = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private sealed class StubSettingsStore(StubSettingsStore.Ledger ledger) : IIntegrationSettingsStore
    {
        public sealed class Ledger
        {
            public List<IReadOnlyDictionary<string, string>> Saved { get; } = [];
            public int Deleted { get; set; }
            public bool InsideCoordinatedWrite { get; set; }
            public List<bool> ReadsInsideCoordinatedWrite { get; } = [];
            public Dictionary<(string IntegrationKey, string SettingKey), object?> Values { get; } = [];
        }

        public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
        {
            ledger.ReadsInsideCoordinatedWrite.Add(ledger.InsideCoordinatedWrite);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["secret"] = $"value-for-{instanceId}",
                ["OnvifHost"] = "192.168.1.20",
                ["Label"] = "Hall",
            });
        }
        public Task SaveInstanceConfigAsync(Guid instanceId, IReadOnlyDictionary<string, string> config, IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default)
        {
            ledger.Saved.Add(config);
            return Task.CompletedTask;
        }
        public Task DeleteInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
        {
            ledger.Deleted++;
            return Task.CompletedTask;
        }
        public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
        {
            ledger.Values[(integrationKey, settingKey)] = value;
            return Task.CompletedTask;
        }
        public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken)
            => Task.FromResult(ledger.Values.TryGetValue((integrationKey, settingKey), out var value) ? (TValue?)value : default);
    }

    private sealed class LedgerWriteCoordinator(StubSettingsStore.Ledger ledger) : IInstanceConfigWriteCoordinator
    {
        public async Task ExecuteAsync(Guid instanceId, Func<IReadOnlyCollection<string>, CancellationToken, Task> write, CancellationToken cancellationToken)
        {
            ledger.InsideCoordinatedWrite = true;
            try
            {
                await write([], cancellationToken);
            }
            finally
            {
                ledger.InsideCoordinatedWrite = false;
            }
        }
    }

    private static ServiceProvider BuildProvider() => BuildProvider(new StubSettingsStore.Ledger());

    private static ServiceProvider BuildProvider(StubSettingsStore.Ledger ledger)
    {
        var dbName = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddSingleton(ledger);
        services.AddScoped<IIntegrationSettingsStore, StubSettingsStore>();
        services.AddScoped<IInstanceConfigWriteCoordinator, LedgerWriteCoordinator>();
        var sp = services.BuildServiceProvider();

        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginInstances.Add(new PluginInstance(OwnInstance, "spotify", "Spotify A", true, DateTimeOffset.UtcNow));
        db.PluginInstances.Add(new PluginInstance(SiblingInstance, "spotify", "Spotify B", true, DateTimeOffset.UtcNow));
        db.PluginInstances.Add(new PluginInstance(ForeignInstance, "tesla", "Tesla A", true, DateTimeOffset.UtcNow));
        db.SaveChanges();
        return sp;
    }

    private static ScopedSettingsStoreAccess Sut(ServiceProvider sp, params string[] hosts)
        => SutOwnedBy(sp, "spotify", hosts);

    private static ScopedSettingsStoreAccess SutOwnedBy(ServiceProvider sp, string ownerPluginTypeId, params string[] hosts)
        => new(sp.GetRequiredService<IServiceScopeFactory>(), ownerPluginTypeId, OwnInstance, PluginConfigHostFields.ReadBy(hosts));

    private static readonly string[] OnvifTokenHosts = ["config:OnvifHost:host", "*.vendor.example"];

    private static Dictionary<string, string> Config(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => pair.Value);

    public static TheoryData<string, Dictionary<string, string>> WritesThatTouchTheHostField => new()
    {
        { "points the field elsewhere", Config(("secret", "s"), ("OnvifHost", "broker.local"), ("Label", "Hall")) },
        { "adds a host field next to an allowed change", Config(("secret", "s"), ("OnvifHost", "192.168.1.20"), ("onvifHost", "broker.local"), ("Label", "Garage")) },
        { "spells the key in another case", Config(("secret", "s"), ("onvifhost", "broker.local"), ("Label", "Hall")) },
        { "empties the field", Config(("secret", "s"), ("OnvifHost", ""), ("Label", "Hall")) },
        { "drops the field", Config(("secret", "s"), ("Label", "Hall")) },
    };

    [Theory]
    [MemberData(nameof(WritesThatTouchTheHostField))]
    public async Task Refuses_a_whole_config_write_that_changes_a_field_a_host_token_reads(string because, Dictionary<string, string> written)
    {
        var ledger = new StubSettingsStore.Ledger();
        var sp = BuildProvider(ledger);

        Func<Task> act = () => Sut(sp, OnvifTokenHosts).WithSettingsStoreAsync((s, ct) =>
            s.SaveInstanceConfigAsync(OwnInstance, written, null, DateTimeOffset.UtcNow, ct), CancellationToken.None);

        (await act.Should().ThrowAsync<PluginPermissionDeniedException>(because))
            .Which.Code.Should().Be(PluginConfigHostFields.WriteRefusedCode);
        ledger.Saved.Should().BeEmpty(because);
    }

    public static TheoryData<string, string[], Dictionary<string, string>> WritesThatKeepTheHostField => new()
    {
        { "only a non-token field changes", OnvifTokenHosts, Config(("secret", "s"), ("OnvifHost", "192.168.1.20"), ("Label", "Garage")) },
        { "the key is spelled in another case with the same value", OnvifTokenHosts, Config(("onvifhost", "192.168.1.20"), ("Label", "Garage")) },
        { "the manifest names no config token", ["*.vendor.example"], Config(("OnvifHost", "broker.local"), ("Label", "Garage")) },
    };

    [Theory]
    [MemberData(nameof(WritesThatKeepTheHostField))]
    public async Task Stores_a_config_write_that_leaves_every_host_token_field_as_it_is(string because, string[] hosts, Dictionary<string, string> written)
    {
        var ledger = new StubSettingsStore.Ledger();
        var sp = BuildProvider(ledger);

        await Sut(sp, hosts).WithSettingsStoreAsync((s, ct) =>
            s.SaveInstanceConfigAsync(OwnInstance, written, null, DateTimeOffset.UtcNow, ct), CancellationToken.None);

        ledger.Saved.Should().ContainSingle(because).Which.Should().BeEquivalentTo(written);
    }

    [Fact]
    public async Task Refuses_a_sibling_instance_write_that_changes_its_host_token_field()
    {
        var ledger = new StubSettingsStore.Ledger();
        var sp = BuildProvider(ledger);
        var access = Sut(sp, OnvifTokenHosts);

        Func<Task> act = () => access.WithSettingsStoreAsync((s, ct) =>
            s.SaveInstanceConfigAsync(SiblingInstance, Config(("OnvifHost", "broker.local")), null, DateTimeOffset.UtcNow, ct),
            CancellationToken.None);

        (await act.Should().ThrowAsync<PluginPermissionDeniedException>())
            .Which.Code.Should().Be(PluginConfigHostFields.WriteRefusedCode);
        await access.WithSettingsStoreAsync((s, ct) =>
            s.SaveInstanceConfigAsync(SiblingInstance, Config(("OnvifHost", "192.168.1.20"), ("Label", "Garage")), null, DateTimeOffset.UtcNow, ct),
            CancellationToken.None);
        ledger.Saved.Should().ContainSingle();
    }

    [Fact]
    public async Task Compares_against_the_stored_config_inside_the_coordinated_write()
    {
        var ledger = new StubSettingsStore.Ledger();
        var sp = BuildProvider(ledger);

        await Sut(sp, OnvifTokenHosts).WithSettingsStoreAsync((s, ct) =>
            s.SaveInstanceConfigAsync(OwnInstance, Config(("OnvifHost", "192.168.1.20"), ("Label", "Garage")), null, DateTimeOffset.UtcNow, ct),
            CancellationToken.None);

        ledger.ReadsInsideCoordinatedWrite.Should().Equal(true);
    }

    [Fact]
    public async Task Refuses_deleting_a_config_whose_host_token_field_is_set()
    {
        var ledger = new StubSettingsStore.Ledger();
        var sp = BuildProvider(ledger);

        Func<Task> act = () => Sut(sp, OnvifTokenHosts).WithSettingsStoreAsync((s, ct) =>
            s.DeleteInstanceConfigAsync(OwnInstance, ct), CancellationToken.None);

        (await act.Should().ThrowAsync<PluginPermissionDeniedException>())
            .Which.Code.Should().Be(PluginConfigHostFields.WriteRefusedCode);
        ledger.Deleted.Should().Be(0);

        await Sut(sp, "*.vendor.example").WithSettingsStoreAsync((s, ct) => s.DeleteInstanceConfigAsync(OwnInstance, ct), CancellationToken.None);
        ledger.Deleted.Should().Be(1);
    }

    public static TheoryData<string, string[], bool> WiredHostTokenSources => new()
    {
        { "the manifest requests the token", ["config:OnvifHost:host"], true },
        { "the manifest names no config token", ["*.vendor.example"], false },
    };

    [Theory]
    [MemberData(nameof(WiredHostTokenSources))]
    public async Task The_wired_settings_facade_guards_the_fields_the_manifest_tokens_read(
        string because, string[] requestedHosts, bool refused)
    {
        var ledger = new StubSettingsStore.Ledger();
        var sp = BuildProvider(ledger);
        var context = new PluginHostServicesContext(PluginHostServicesFlow.SteadyState, OwnInstance, true, Guid.NewGuid(), "spotify",
            new PluginManifestPermissions([PluginPermissions.Settings], [], [], requestedHosts), Guid.NewGuid(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        var bag = Wiring(sp).Wire([PluginPermissions.Settings], PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, context);
        var settings = (ISettingsStoreAccess)bag[typeof(ISettingsStoreAccess)];
        Func<Task> act = () => settings.WithSettingsStoreAsync((s, ct) =>
            s.SaveInstanceConfigAsync(OwnInstance, Config(("OnvifHost", "broker.local")), null, DateTimeOffset.UtcNow, ct),
            CancellationToken.None);

        if (refused)
        {
            (await act.Should().ThrowAsync<PluginPermissionDeniedException>(because))
                .Which.Code.Should().Be(PluginConfigHostFields.WriteRefusedCode);
            ledger.Saved.Should().BeEmpty(because);
        }
        else
        {
            await act.Should().NotThrowAsync(because);
            ledger.Saved.Should().ContainSingle(because);
        }
    }

    private static DefaultSubFacadeWiring Wiring(ServiceProvider sp)
    {
        var ssrfOptions = Microsoft.Extensions.Options.Options.Create(new SsrfGuardOptions());
        var logs = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
        return new DefaultSubFacadeWiring(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NSubstitute.Substitute.For<StackExchange.Redis.IConnectionMultiplexer>(),
            new InfrastructureDeviceStateFeed(Microsoft.Extensions.Logging.Abstractions.NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(Microsoft.Extensions.Logging.Abstractions.NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            new SsrfGuard(ssrfOptions,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SsrfGuard>.Instance,
                HostTlsTrust.None, CertificateRejectionAlertReporter.None),
            ssrfOptions, HostTlsTrust.None,
            logs,
            NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            NSubstitute.Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            NSubstitute.Substitute.For<Reeve.Infrastructure.Workloads.Gateway.Observation.IWorkloadObservationViews>(),
            new OpenEgressAlerts(),
            Microsoft.Extensions.Options.Options.Create(new PluginEgressOptions()),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());
    }

    [Fact]
    public async Task Reads_own_instance_config()
    {
        var sp = BuildProvider();
        var cfg = await Sut(sp).WithSettingsStoreAsync((s, ct) => s.GetInstanceConfigAsync(OwnInstance, ct), CancellationToken.None);
        cfg.Should().ContainKey("secret");
    }

    [Fact]
    public async Task Reads_same_type_sibling_instance_config()
    {
        var sp = BuildProvider();
        var cfg = await Sut(sp).WithSettingsStoreAsync((s, ct) => s.GetInstanceConfigAsync(SiblingInstance, ct), CancellationToken.None);
        cfg.Should().ContainKey("secret");
    }

    [Fact]
    public async Task Denies_reading_a_foreign_plugin_type_instance_config()
    {
        var sp = BuildProvider();
        Func<Task> act = () => Sut(sp).WithSettingsStoreAsync((s, ct) => s.GetInstanceConfigAsync(ForeignInstance, ct), CancellationToken.None);
        await act.Should().ThrowAsync<PluginPermissionDeniedException>();
    }

    [Fact]
    public async Task Denies_writing_a_foreign_plugin_type_instance_config()
    {
        var sp = BuildProvider();
        Func<Task> act = () => Sut(sp).WithSettingsStoreAsync((s, ct) =>
            s.SaveInstanceConfigAsync(ForeignInstance, new Dictionary<string, string> { ["x"] = "pwn" }, null, DateTimeOffset.UtcNow, ct), CancellationToken.None);
        await act.Should().ThrowAsync<PluginPermissionDeniedException>();
    }

    [Fact]
    public async Task Denies_arbitrary_global_settings_key_like_oidc()
    {
        var sp = BuildProvider();
        Func<Task> act = () => Sut(sp).WithSettingsStoreAsync((s, ct) => s.GetValueAsync<string>("oidc", "settings", ct), CancellationToken.None);
        await act.Should().ThrowAsync<PluginPermissionDeniedException>();
    }

    [Theory]
    [InlineData("oidc", "settings")]
    [InlineData("mediaPlane", "switches")]
    [InlineData("matter-bridge", "config")]
    public async Task A_plugin_whose_type_id_equals_a_host_key_never_reaches_the_host_row(string hostKey, string settingKey)
    {
        var ledger = new StubSettingsStore.Ledger();
        ledger.Values[(hostKey, settingKey)] = "host-owned";
        var sp = BuildProvider(ledger);
        var access = SutOwnedBy(sp, hostKey);

        var readBefore = await access.WithSettingsStoreAsync((s, ct) => s.GetValueAsync<string>(hostKey, settingKey, ct), CancellationToken.None);
        await access.WithSettingsStoreAsync((s, ct) => s.SaveValueAsync(hostKey, settingKey, "plugin-written", DateTimeOffset.UtcNow, ct), CancellationToken.None);
        var readBack = await access.WithSettingsStoreAsync((s, ct) => s.GetValueAsync<string>(hostKey.ToUpperInvariant(), settingKey, ct), CancellationToken.None);

        readBefore.Should().BeNull();
        readBack.Should().Be("plugin-written");
        ledger.Values[(hostKey, settingKey)].Should().Be("host-owned");
    }

    [Fact]
    public async Task Keeps_values_under_an_instance_key_on_the_instance_row_key()
    {
        var ledger = new StubSettingsStore.Ledger();
        var sp = BuildProvider(ledger);
        var instanceKey = OwnInstance.ToString("N");

        await Sut(sp).WithSettingsStoreAsync((s, ct) => s.SaveValueAsync(instanceKey, "oauth-refresh-tokens", "t", DateTimeOffset.UtcNow, ct), CancellationToken.None);

        ledger.Values.Should().ContainKey((instanceKey, "oauth-refresh-tokens"));
    }

    [Fact]
    public async Task Refuses_settings_for_a_type_id_too_long_for_a_settings_key()
    {
        var sp = BuildProvider();
        var longest = new string('a', PluginSettingsKey.MaxPluginTypeIdLength);
        var tooLong = longest + "a";

        await SutOwnedBy(sp, longest).WithSettingsStoreAsync((s, ct) => s.GetValueAsync<string>(longest, "k", ct), CancellationToken.None);
        Func<Task> act = () => SutOwnedBy(sp, tooLong).WithSettingsStoreAsync((s, ct) => s.GetValueAsync<string>(tooLong, "k", ct), CancellationToken.None);

        (await act.Should().ThrowAsync<PluginPermissionDeniedException>()).Which.Code.Should().Be(PluginPermissions.Settings);
    }

    [Fact]
    public async Task Allows_value_under_own_instance_key()
    {
        var sp = BuildProvider();
        Func<Task> act = () => Sut(sp).WithSettingsStoreAsync((s, ct) => s.GetValueAsync<string>(OwnInstance.ToString("N"), "oauth-refresh-tokens", ct), CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Denies_value_under_a_foreign_instance_key()
    {
        var sp = BuildProvider();
        Func<Task> act = () => Sut(sp).WithSettingsStoreAsync((s, ct) => s.GetValueAsync<string>(ForeignInstance.ToString("N"), "oauth-refresh-tokens", ct), CancellationToken.None);
        await act.Should().ThrowAsync<PluginPermissionDeniedException>();
    }

    [Fact]
    public async Task Denies_reading_a_foreign_instance_key_with_generated_metadata()
    {
        var sp = BuildProvider();
        Func<Task> act = () => Sut(sp).WithSettingsStoreAsync(
            (s, ct) => s.GetValueAsync(ForeignInstance.ToString("N"), "cursor", PluginJson.Default.PluginCursor, ct), CancellationToken.None);
        await act.Should().ThrowAsync<PluginPermissionDeniedException>();
    }

    [Fact]
    public async Task Denies_writing_a_foreign_instance_key_with_generated_metadata()
    {
        var sp = BuildProvider();
        Func<Task> act = () => Sut(sp).WithSettingsStoreAsync(
            (s, ct) => s.SaveValueAsync(ForeignInstance.ToString("N"), "cursor", new PluginCursor("p", 0, []), PluginJson.Default.PluginCursor,
                DateTimeOffset.UtcNow, ct), CancellationToken.None);
        await act.Should().ThrowAsync<PluginPermissionDeniedException>();
    }
}
