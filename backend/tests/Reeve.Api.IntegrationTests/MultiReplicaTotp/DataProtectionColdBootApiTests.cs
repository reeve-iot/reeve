using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.KeyManagement.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;

namespace Reeve.Api.IntegrationTests.MultiReplicaTotp;

[Collection("IntegrationTests")]
public sealed class DataProtectionColdBootApiTests : IAsyncLifetime
{
    private static readonly TimeSpan RendezvousTimeout = TimeSpan.FromSeconds(20);

    private readonly MultiReplicaTotpTestFixture fixture = new();
    private readonly List<TotpReplicaApiFactory> replicas = [];

    public async ValueTask InitializeAsync() => await fixture.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        foreach (var replica in replicas)
        {
            await DisposeReplicaAsync(replica);
        }

        await fixture.DisposeAsync();
    }

    [Fact]
    public async Task Replicas_cold_booting_together_share_one_key_and_read_each_others_secrets()
    {
        var rendezvous = Rendezvous();
        var replicaA = ColdReplica("A", rendezvous);
        var replicaB = ColdReplica("B", rendezvous);

        await BootTogetherAsync(replicaA, replicaB);

        KeyManager(replicaA).GetAllKeys().Should().ContainSingle(
            "the initializer creates the first key under a lock, before either replica's ring loads");

        var ringA = CurrentRing(replicaA);
        var ringB = CurrentRing(replicaB);
        ringB.DefaultKeyId.Should().Be(ringA.DefaultKeyId, "both rings must resolve the one key that exists");
        ringA.GetAuthenticatedEncryptorByKeyId(ringB.DefaultKeyId, out _).Should().NotBeNull();
        ringB.GetAuthenticatedEncryptorByKeyId(ringA.DefaultKeyId, out _).Should().NotBeNull();

        var encryptorA = replicaA.Services.GetRequiredService<TotpSecretEncryptor>();
        var encryptorB = replicaB.Services.GetRequiredService<TotpSecretEncryptor>();
        var secret = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };

        encryptorB.Decrypt(encryptorA.Encrypt(secret)).Should().Equal(secret);
        encryptorA.Decrypt(encryptorB.Encrypt(secret)).Should().Equal(secret);
    }

    [Fact]
    public async Task Concurrent_initializers_on_an_empty_key_table_create_one_key()
    {
        var rendezvous = Rendezvous();
        var replicaA = ColdReplica("A", rendezvous);
        var replicaB = ColdReplica("B", rendezvous);
        await BootTogetherAsync(replicaA, replicaB);

        rendezvous.Reset();
        rendezvous.ReleaseOnlyForQueuedPeer = true;
        await DeleteAllKeysAsync(replicaA);

        var created = await Task.WhenAll(
            Task.Run(() => RunBootstrapperAsync(replicaA)),
            Task.Run(() => RunBootstrapperAsync(replicaB)));

        created.Count(createdKey => createdKey).Should().Be(1, "the advisory lock lets one replica create the key and the other find it");
        KeyManager(replicaA).GetAllKeys().Should().ContainSingle();
    }

    [Fact]
    public async Task A_cold_boot_after_every_key_was_revoked_creates_one_successor()
    {
        await RunMigrateOnlyJobAsync();
        await using (var keyStore = KeyStoreWithoutAHost())
        {
            keyStore.GetRequiredService<IKeyManager>().RevokeAllKeys(DateTimeOffset.UtcNow, "test");
        }

        var rendezvous = Rendezvous();
        var replicaA = ColdReplica("A", rendezvous);
        var replicaB = ColdReplica("B", rendezvous);
        await BootTogetherAsync(replicaA, replicaB);

        var successors = KeyManager(replicaA).GetAllKeys().Where(key => !key.IsRevoked).ToList();
        successors.Should().ContainSingle("a revoked key is not usable, so the initializer must make one that is");
        CurrentRing(replicaA).DefaultKeyId.Should().Be(successors[0].KeyId);
        CurrentRing(replicaB).DefaultKeyId.Should().Be(successors[0].KeyId);
    }

    [Fact]
    public async Task A_cold_boot_whose_newest_key_is_revoked_creates_the_default_the_library_lacks()
    {
        var before = await SeedKeyTableAsync(keyManager =>
        {
            var now = DateTimeOffset.UtcNow;
            keyManager.CreateNewKey(now - TimeSpan.FromDays(30), now + TimeSpan.FromDays(30));
            var newest = keyManager.CreateNewKey(now - TimeSpan.FromDays(1), now + TimeSpan.FromDays(30));
            keyManager.RevokeKey(newest.KeyId, "test");
        });

        var rendezvous = Rendezvous();
        var replicaA = ColdReplica("A", rendezvous);
        var replicaB = ColdReplica("B", rendezvous);
        await BootTogetherAsync(replicaA, replicaB);

        var created = CreatedSince(KeyManager(replicaA), before);
        created.Should().ContainSingle("the newest key is revoked, so the library has no default and the initializer must make one");
        created[0].IsRevoked.Should().BeFalse();
        CurrentRing(replicaA).DefaultKeyId.Should().Be(created[0].KeyId);
        CurrentRing(replicaB).DefaultKeyId.Should().Be(created[0].KeyId, "a peer's ring must resolve the same key");
    }

    [Fact]
    public async Task A_cold_boot_on_a_table_of_expired_keys_creates_an_active_one()
    {
        var before = await SeedKeyTableAsync(keyManager =>
        {
            var now = DateTimeOffset.UtcNow;
            keyManager.CreateNewKey(now - TimeSpan.FromDays(100), now - TimeSpan.FromDays(10));
        });

        var rendezvous = Rendezvous();
        var replicaA = ColdReplica("A", rendezvous);
        var replicaB = ColdReplica("B", rendezvous);
        await BootTogetherAsync(replicaA, replicaB);

        var created = CreatedSince(KeyManager(replicaA), before);
        created.Should().ContainSingle("an expired key is not a default, so the initializer must make one");
        CurrentRing(replicaA).DefaultKeyId.Should().Be(created[0].KeyId);
        CurrentRing(replicaB).DefaultKeyId.Should().Be(created[0].KeyId, "a peer's ring must resolve the same key");
    }

    [Fact]
    public async Task Concurrent_serving_bootstraps_without_migrations_converge_when_all_keys_are_expired()
    {
        await SeedKeyTableAsync(keyManager =>
        {
            var now = DateTimeOffset.UtcNow;
            keyManager.CreateNewKey(now - TimeSpan.FromDays(100), now - TimeSpan.FromDays(10));
        });

        var rendezvous = Rendezvous();
        var replicaA = ColdServingReplica("A", rendezvous);
        var replicaB = ColdServingReplica("B", rendezvous);
        await BootTogetherAsync(replicaA, replicaB);

        CurrentRing(replicaA).DefaultKeyId.Should().Be(CurrentRing(replicaB).DefaultKeyId,
            "without the boot bootstrap, AutoGenerateKeys=false makes both replicas block after reading the empty usable-key set");
        CurrentRing(replicaA).DefaultKeyId.Should().NotBeEmpty();
        KeyManager(replicaA).GetAllKeys().Where(key => key.ExpirationDate > DateTimeOffset.UtcNow && !key.IsRevoked)
            .Should().ContainSingle("the advisory lock permits only one usable successor");
    }

    [Fact]
    public async Task Concurrent_serving_bootstraps_without_migrations_converge_when_only_key_is_revoked()
    {
        await SeedKeyTableAsync(keyManager =>
        {
            var now = DateTimeOffset.UtcNow;
            var key = keyManager.CreateNewKey(now - TimeSpan.FromDays(1), now + TimeSpan.FromDays(30));
            keyManager.RevokeKey(key.KeyId, "test");
        });

        var rendezvous = Rendezvous();
        var replicaA = ColdServingReplica("A", rendezvous);
        var replicaB = ColdServingReplica("B", rendezvous);
        await BootTogetherAsync(replicaA, replicaB);

        CurrentRing(replicaA).DefaultKeyId.Should().Be(CurrentRing(replicaB).DefaultKeyId,
            "without the boot bootstrap, AutoGenerateKeys=false makes both replicas block after reading the revoked-only key set");
        KeyManager(replicaA).GetAllKeys().Where(key => key.ExpirationDate > DateTimeOffset.UtcNow && !key.IsRevoked)
            .Should().ContainSingle("the revoked-only ring needs one usable successor");
    }

    [Fact]
    public async Task The_bootstrapper_creates_a_key_when_the_newest_key_is_revoked()
    {
        var replica = ReplicaThatNeverAutoCreatesKeys();
        _ = replica.Services;
        await DeleteAllKeysAsync(replica);
        var keyManager = KeyManager(replica);
        var now = DateTimeOffset.UtcNow;
        keyManager.CreateNewKey(now - TimeSpan.FromDays(30), now + TimeSpan.FromDays(30));
        var newest = keyManager.CreateNewKey(now - TimeSpan.FromDays(1), now + TimeSpan.FromDays(30));
        keyManager.RevokeKey(newest.KeyId, "test");
        var before = keyManager.GetAllKeys().Select(key => key.KeyId).ToHashSet();

        (await RunBootstrapperAsync(replica)).Should().BeTrue("the newest key is revoked, so the library has no default");

        var created = CreatedSince(keyManager, before);
        created.Should().ContainSingle();
        created[0].IsRevoked.Should().BeFalse();
        created[0].ActivationDate.Should().BeOnOrBefore(DateTimeOffset.UtcNow);
        created[0].ExpirationDate.Should().BeAfter(DateTimeOffset.UtcNow);
        var resolved = replica.Services.GetRequiredService<IDefaultKeyResolver>()
            .ResolveDefaultKeyPolicy(DateTimeOffset.UtcNow, keyManager.GetAllKeys());
        resolved.DefaultKey.Should().NotBeNull("the library must find a default key after the bootstrapper ran");
        resolved.DefaultKey!.KeyId.Should().Be(created[0].KeyId, "the library must resolve the key the bootstrapper made");
    }

    [Fact]
    public async Task The_bootstrapper_creates_a_key_when_every_key_has_expired()
    {
        var replica = ReplicaThatNeverAutoCreatesKeys();
        _ = replica.Services;
        await DeleteAllKeysAsync(replica);
        var keyManager = KeyManager(replica);
        var now = DateTimeOffset.UtcNow;
        keyManager.CreateNewKey(now - TimeSpan.FromDays(100), now - TimeSpan.FromDays(10));
        var before = keyManager.GetAllKeys().Select(key => key.KeyId).ToHashSet();

        (await RunBootstrapperAsync(replica)).Should().BeTrue("the only key has expired, so the library has no default");

        var created = CreatedSince(keyManager, before);
        created.Should().ContainSingle();
        created[0].IsRevoked.Should().BeFalse();
        created[0].ActivationDate.Should().BeOnOrBefore(DateTimeOffset.UtcNow);
        created[0].ExpirationDate.Should().BeAfter(DateTimeOffset.UtcNow);
        var resolved = replica.Services.GetRequiredService<IDefaultKeyResolver>()
            .ResolveDefaultKeyPolicy(DateTimeOffset.UtcNow, keyManager.GetAllKeys());
        resolved.DefaultKey.Should().NotBeNull("the library must find a default key after the bootstrapper ran");
        resolved.DefaultKey!.KeyId.Should().Be(created[0].KeyId, "the library must resolve the key the bootstrapper made");
    }

    [Fact]
    public async Task The_migrate_only_job_creates_the_first_key_of_a_fresh_database()
    {
        await RunMigrateOnlyJobAsync();

        (await CountKeysAsync()).Should().Be(1, "the migrate-only job migrates, so it must create the first key — and only one");
    }

    private async Task<HashSet<Guid>> SeedKeyTableAsync(Action<IKeyManager> seed)
    {
        await RunMigrateOnlyJobAsync();
        await using var keyStore = KeyStoreWithoutAHost();
        await using (var scope = keyStore.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DataProtectionKeys.ExecuteDeleteAsync();
        }

        var keyManager = keyStore.GetRequiredService<IKeyManager>();
        seed(keyManager);
        return keyManager.GetAllKeys().Select(key => key.KeyId).ToHashSet();
    }

    private ServiceProvider KeyStoreWithoutAHost()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options => options.UseNpgsql(fixture.PostgresConnectionString).UseTimescaleDb());
        services.AddDataProtection().PersistKeysToDbContext<ReeveDbContext>();
        return services.BuildServiceProvider();
    }

    private async Task RunMigrateOnlyJobAsync()
    {
        var apiAssemblyPath = typeof(Program).Assembly.Location;
        File.Exists(apiAssemblyPath).Should().BeTrue("Reeve.Api.dll is built into the test output by the project reference");

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(apiAssemblyPath);
        psi.ArgumentList.Add("--migrate-only");
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        psi.Environment["REPLICA_ID"] = $"it-{Guid.NewGuid():N}";
        psi.Environment["ASPNETCORE_CONTENTROOT"] = AppContext.BaseDirectory;
        psi.Environment["DOTNET_CONTENTROOT"] = AppContext.BaseDirectory;
        psi.Environment["ConnectionStrings__PrimaryDatabase"] = fixture.PostgresConnectionString;
        psi.Environment["Redis__ConnectionString"] = fixture.RedisConnectionString;
        psi.Environment["BootstrapAdmin__InitialPassword"] = "MigrateOnlyJobPassword123!";
        psi.Environment["Authentication__Jwt__SigningKey"] = "MigrateOnlyJobJwtSigningKeyMustBeAtLeast32CharsLong0123";
        psi.Environment["Authentication__Oidc__StateSigningKey"] = "MigrateOnlyJobOidcStateSigningKeyMustBeAtLeast32CharsLong";
        psi.Environment["Bootstrap__WatchdogEnabled"] = "false";

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var killCts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(killCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"The migrate-only job did not exit.\n[stdout]\n{stdout}\n[stderr]\n{stderr}");
        }

        process.ExitCode.Should().Be(0, $"the migrate-only job initialises and exits 0.\n[stdout]\n{stdout}\n[stderr]\n{stderr}");
    }

    private static List<IKey> CreatedSince(IKeyManager keyManager, HashSet<Guid> seeded) =>
        keyManager.GetAllKeys().Where(key => !seeded.Contains(key.KeyId)).ToList();

    private KeyStoreRendezvous Rendezvous() =>
        new(2, RendezvousTimeout, fixture.PostgresConnectionString);

    private async Task<long> CountKeysAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM integration.data_protection_keys";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private TotpReplicaApiFactory ColdReplica(string name, KeyStoreRendezvous rendezvous) => Track(
        new TotpReplicaApiFactory(fixture)
        {
            ConfigureReplicaServices = services => services.PostConfigure<KeyManagementOptions>(options =>
                options.XmlRepository = rendezvous.Wrap(
                    name, options.XmlRepository ?? throw new InvalidOperationException("no key store"))),
        });

    private TotpReplicaApiFactory ColdServingReplica(string name, KeyStoreRendezvous rendezvous) => Track(
        new TotpReplicaApiFactory(fixture)
        {
            Settings = { ["Database:Startup:RunMigrationsOnStartup"] = "false" },
            ConfigureReplicaServices = services => services.PostConfigure<KeyManagementOptions>(options =>
            {
                options.XmlRepository = rendezvous.Wrap(
                    name, options.XmlRepository ?? throw new InvalidOperationException("no key store"));
                options.AutoGenerateKeys = false;
            }),
        });

    private TotpReplicaApiFactory ReplicaThatNeverAutoCreatesKeys() => Track(
        new TotpReplicaApiFactory(fixture)
        {
            ConfigureReplicaServices = services =>
                services.PostConfigure<KeyManagementOptions>(options => options.AutoGenerateKeys = false),
        });

    private TotpReplicaApiFactory Track(TotpReplicaApiFactory replica)
    {
        replicas.Add(replica);
        return replica;
    }

    private static Task BootTogetherAsync(TotpReplicaApiFactory replicaA, TotpReplicaApiFactory replicaB) =>
        Task.WhenAll(
            Task.Run(() => { _ = replicaA.Services; }),
            Task.Run(() => { _ = replicaB.Services; }));

    private static async Task<bool> RunBootstrapperAsync(TotpReplicaApiFactory replica)
    {
        using var scope = replica.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DataProtectionKeyBootstrapper>().EnsureActiveKeyAsync();
    }

    private static async Task DeleteAllKeysAsync(TotpReplicaApiFactory replica)
    {
        using var scope = replica.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await dbContext.Database.ExecuteSqlRawAsync("DELETE FROM integration.data_protection_keys");
        await DeletePoolAuthorityAsync(replica);
    }

    private static async Task DeletePoolAuthorityAsync(TotpReplicaApiFactory replica)
    {
        using var scope = replica.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().IntegrationSettings
            .Where(setting => setting.IntegrationKey == PoolCaStore.IntegrationKey && setting.SettingKey == PoolCaStore.SettingKey)
            .ExecuteDeleteAsync();
    }

    private static IKeyManager KeyManager(TotpReplicaApiFactory replica) =>
        replica.Services.GetRequiredService<IKeyManager>();

    private static IKeyRing CurrentRing(TotpReplicaApiFactory replica) =>
        replica.Services.GetRequiredService<IKeyRingProvider>().GetCurrentKeyRing();

    private static async Task DisposeReplicaAsync(TotpReplicaApiFactory replica)
    {
        try
        {
            await replica.DisposeAsync();
        }
        catch (TaskCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
