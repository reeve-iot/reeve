using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class ObjectStorageProviderStoreTests
{
    private sealed record Harness(
        ServiceProvider Services, IObjectStorageAdministrationService Admin, IFeatureConfig<ObjectStorageConfig> Feature);

    private static Harness Build(ReeveDbContext db, ObjectStorageConfig? managed = null, IHostBuildConsensus? consensus = null,
        IReadOnlyDictionary<string, IObjectStorageBackend>? backends = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(db.Database.GetConnectionString()!));
        services.AddSingleton<IDataProtectionProvider>(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton<RuntimeSettingsEncryptor>();
        services.AddScoped<IRuntimeSettingsStore, RuntimeSettingsStore>();
        services.AddKnownSecretRegistry();
        services.AddSingleton<MigrationStatusCache>();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton<IConfigView<ObjectStorageConfig>>(new SettableConfigView<ObjectStorageConfig>());
        services.AddSingleton<ObjectStorageProviderCatalog>();
        services.AddSingleton<ManagedObjectStorageApplier>();
        services.AddSingleton<IManagedFeatures>(managed is null
            ? ManagedFeatureSet.None
            : new ManagedFeatureSet([FeatureKeys.ObjectStorage]));
        var feature = Substitute.For<IFeatureConfig<ObjectStorageConfig>>();
        feature.IsManaged.Returns(managed is not null);
        if (managed is not null)
        {
            feature.When(f => f.EnsureWritable()).Do(_ => throw new FeatureManagedException(FeatureKeys.ObjectStorage));
        }

        services.AddSingleton(feature);
        services.AddSingleton(Substitute.For<IObjectStorageProvider>());
        services.AddLogging();
        if (consensus is not null)
        {
            services.AddSingleton(consensus);
        }

        if (backends is not null)
        {
            services.AddScoped<IObjectStorageBackendResolver>(_ => new MapBackendResolver(backends));
        }

        services.AddScoped<IObjectStorageAdministrationService>(sp => new ObjectStorageAdministrationService(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<MigrationStatusCache>(),
            DeploymentCapabilities.All, NullLogger<ObjectStorageAdministrationService>.Instance));
        var provider = services.BuildServiceProvider();
        if (managed is not null)
        {
            provider.GetRequiredService<ManagedObjectStorageApplier>().Apply(managed);
        }

        return new Harness(provider, provider.CreateScope().ServiceProvider.GetRequiredService<IObjectStorageAdministrationService>(), feature);
    }

    private static ObjectStorageProviderRequest Cold(string name = "cold", string bucket = "bucket-a", string? secret = "top-secret") => new()
    {
        Name = name, Kind = "s3", Bucket = bucket, AccessKey = "ak", SecretKey = secret, Region = "eu-west-1", Prefix = "p",
    };

    private static async Task SetActiveAsync(Harness h, string provider)
    {
        using var scope = h.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IRuntimeSettingsStore>()
            .SetAsync("object_storage", "active_backend", provider, sensitive: false);
    }

    private static async Task InsertMigrationAsync(Harness h, string source, string target, string status)
    {
        using var scope = h.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = Guid.NewGuid(), SourceBackend = source, TargetBackend = target, TargetConfig = "{}", Status = status,
            StartedUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<StorageProviderRefusedException> RefusalOf(Func<Task> act) =>
        (await act.Should().ThrowAsync<StorageProviderRefusedException>()).Which;

    [Fact]
    public async Task A_provider_is_stored_with_its_secret_encrypted_and_listed_without_it()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_provider_is_stored_with_its_secret_encrypted_and_listed_without_it));
        var h = Build(db);

        var added = await h.Admin.AddProviderAsync(Cold());

        added.SecretKeySet.Should().BeTrue();
        using var verify = await TestDbContextFactory.CreateAsync(nameof(A_provider_is_stored_with_its_secret_encrypted_and_listed_without_it), ensureFresh: false);
        var row = await verify.ObjectStorageProviders.AsNoTracking().SingleAsync(p => p.Name == "cold");
        row.Settings.Should().NotContain("top-secret");
        System.Text.Encoding.UTF8.GetString(row.SecretCiphertext!).Should().NotContain("top-secret");
        var state = await h.Admin.GetBackendStateAsync();
        state.Providers.Select(p => p.Name).Should().Equal("db", "cold");
        state.Providers.Single(p => p.Name == "cold").SecretKeySet.Should().BeTrue();
        h.Feature.Received(1).EnsureWritable();
    }

    [Fact]
    public async Task Adding_a_second_provider_with_the_same_name_or_the_reserved_name_is_refused()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Adding_a_second_provider_with_the_same_name_or_the_reserved_name_is_refused));
        var h = Build(db);
        await h.Admin.AddProviderAsync(Cold());

        (await RefusalOf(() => h.Admin.AddProviderAsync(Cold()))).Code.Should().Be("storage_provider_exists");
        (await RefusalOf(() => h.Admin.AddProviderAsync(Cold("db")))).Code.Should().Be("storage_provider_name_reserved");
        await h.Admin.AddProviderAsync(Cold("second", "bucket-b"));
    }

    [Fact]
    public async Task Editing_without_a_secret_keeps_the_stored_one()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Editing_without_a_secret_keeps_the_stored_one));
        var h = Build(db);
        await h.Admin.AddProviderAsync(Cold());

        var updated = await h.Admin.UpdateProviderAsync("cold", Cold(secret: null) with { Region = "us-west-2" });

        updated.Region.Should().Be("us-west-2");
        updated.SecretKeySet.Should().BeTrue();
    }

    [Fact]
    public async Task The_location_of_the_active_provider_is_refused_while_its_credentials_may_change()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(The_location_of_the_active_provider_is_refused_while_its_credentials_may_change));
        var h = Build(db);
        await h.Admin.AddProviderAsync(Cold());
        await SetActiveAsync(h, "cold");

        (await RefusalOf(() => h.Admin.UpdateProviderAsync("cold", Cold(bucket: "elsewhere")))).Code.Should().Be("storage_provider_location_locked");
        var rotated = await h.Admin.UpdateProviderAsync("cold", Cold(secret: "rotated"));
        rotated.Bucket.Should().Be("bucket-a");
    }

    [Fact]
    public async Task A_provider_in_use_cannot_be_removed_and_an_idle_one_can()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_provider_in_use_cannot_be_removed_and_an_idle_one_can));
        var h = Build(db);
        await h.Admin.AddProviderAsync(Cold("active-one"));
        await h.Admin.AddProviderAsync(Cold("target-one", "bucket-b"));
        await h.Admin.AddProviderAsync(Cold("idle", "bucket-c"));
        await SetActiveAsync(h, "active-one");
        await InsertMigrationAsync(h, "active-one", "target-one", ObjectStorageMigrationStatus.Copying);

        (await RefusalOf(() => h.Admin.RemoveProviderAsync("db"))).Code.Should().Be("storage_provider_built_in");
        (await RefusalOf(() => h.Admin.RemoveProviderAsync("active-one"))).Code.Should().Be("storage_provider_active");
        (await RefusalOf(() => h.Admin.RemoveProviderAsync("target-one"))).Code.Should().Be("storage_provider_in_migration");
        await h.Admin.RemoveProviderAsync("idle");

        (await h.Admin.GetBackendStateAsync()).Providers.Select(p => p.Name).Should().NotContain("idle");
    }

    [Fact]
    public async Task Switching_records_a_migration_from_the_active_to_the_chosen_provider_and_refuses_while_it_runs()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Switching_records_a_migration_from_the_active_to_the_chosen_provider_and_refuses_while_it_runs));
        var h = Build(db);
        await h.Admin.AddProviderAsync(Cold());
        await h.Admin.AddProviderAsync(Cold("other", "bucket-b"));

        (await RefusalOf(() => h.Admin.StartSwitchAsync(new SwitchBackendRequest("ghost", true)))).Code.Should().Be("storage_switch_unknown_provider");
        (await RefusalOf(() => h.Admin.StartSwitchAsync(new SwitchBackendRequest("db", true)))).Code.Should().Be("storage_switch_already_active");
        var started = await h.Admin.StartSwitchAsync(new SwitchBackendRequest("cold", true));

        var migration = await h.Admin.GetMigrationStateAsync();
        migration.Id.Should().Be(started.MigrationId);
        (migration.SourceBackend, migration.TargetBackend).Should().Be(("db", "cold"));
        (await RefusalOf(() => h.Admin.StartSwitchAsync(new SwitchBackendRequest("other", true)))).Code.Should().Be("storage_switch_migration_running");
        (await RefusalOf(() => h.Admin.UpdateProviderAsync("cold", Cold(secret: "x")))).Code.Should().Be("storage_provider_migration_target");
    }

    [Fact]
    public async Task Boot_is_refused_when_the_active_provider_has_no_definition_and_allowed_otherwise()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Boot_is_refused_when_the_active_provider_has_no_definition_and_allowed_otherwise));
        var h = Build(db);
        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);

        await SetActiveAsync(h, "s3");
        var refused = () => ObjectStorageProviderBootCheck.EnforceAsync(h.Services);
        await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'s3'*");

        await h.Admin.AddProviderAsync(Cold("s3"));
        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);

        var installed = h.Services.GetRequiredService<ObjectStorageProviderCatalog>().Find("s3");
        installed.Should().NotBeNull("the boot check installs the stored list it validated");
        installed!.Origin.Should().Be(ObjectStorageProviderOrigin.Database);
    }

    [Fact]
    public async Task A_provider_may_not_be_added_on_the_objects_of_another_one()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_provider_may_not_be_added_on_the_objects_of_another_one));
        var h = Build(db);
        await h.Admin.AddProviderAsync(Cold());

        (await RefusalOf(() => h.Admin.AddProviderAsync(Cold("alias")))).Code.Should().Be("storage_provider_location_in_use");
        (await RefusalOf(() => h.Admin.AddProviderAsync(Cold("nested") with { Prefix = "p/inner" }))).Code.Should().Be("storage_provider_location_in_use");
        await h.Admin.AddProviderAsync(Cold("apart") with { Prefix = "q" });
        (await RefusalOf(() => h.Admin.UpdateProviderAsync("apart", Cold("apart", secret: null) with { Prefix = "p" })))
            .Code.Should().Be("storage_provider_location_in_use");
    }

    [Fact]
    public async Task The_source_of_a_completed_migration_cannot_be_edited_or_removed_until_it_is_purged()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(The_source_of_a_completed_migration_cannot_be_edited_or_removed_until_it_is_purged));
        var h = Build(db);
        await h.Admin.AddProviderAsync(Cold("old"));
        await h.Admin.AddProviderAsync(Cold("current", "bucket-b"));
        await SetActiveAsync(h, "current");
        await InsertMigrationAsync(h, "old", "current", ObjectStorageMigrationStatus.Done);

        (await RefusalOf(() => h.Admin.UpdateProviderAsync("old", Cold("old", "bucket-b", secret: null)))).Code.Should().Be("storage_provider_purge_pending");
        (await RefusalOf(() => h.Admin.RemoveProviderAsync("old"))).Code.Should().Be("storage_provider_purge_pending");
        var rotated = await h.Admin.UpdateProviderAsync("old", Cold("old", secret: "rotated") with { Region = "us-west-2" });
        rotated.Region.Should().Be("us-west-2");
    }

    [Fact]
    public async Task The_name_of_a_source_awaiting_purge_cannot_be_added_again_once_its_definition_is_gone()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(The_name_of_a_source_awaiting_purge_cannot_be_added_again_once_its_definition_is_gone));
        var h = Build(db);
        await h.Admin.AddProviderAsync(Cold("current", "bucket-b"));
        await SetActiveAsync(h, "current");
        await InsertMigrationAsync(h, "gone", "current", ObjectStorageMigrationStatus.Done);

        (await RefusalOf(() => h.Admin.AddProviderAsync(Cold("gone", "bucket-z")))).Code.Should().Be("storage_provider_purge_pending");
    }

    [Fact]
    public async Task A_purge_whose_source_reads_the_probe_written_through_the_active_provider_is_refused_and_deletes_nothing()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_purge_whose_source_reads_the_probe_written_through_the_active_provider_is_refused_and_deletes_nothing));
        var store = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        store[("plugin", "kept")] = [1];
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["old"] = new MapObjectStorageBackend(store),
            ["current"] = new MapObjectStorageBackend(store),
        };
        var h = Build(db, backends: backends);
        await h.Admin.AddProviderAsync(Cold("old") with { Endpoint = "http://minio:9000" });
        await h.Admin.AddProviderAsync(Cold("current") with { Endpoint = "http://172.18.0.5:9000" });
        await SetActiveAsync(h, "current");
        await InsertMigrationAsync(h, "old", "current", ObjectStorageMigrationStatus.Done);

        (await RefusalOf(() => h.Admin.PurgeOldBackendAsync())).Code.Should().Be("storage_provider_same_storage");

        store.Keys.Should().Equal(("plugin", "kept"));
    }

    [Fact]
    public async Task A_purge_of_separate_storage_deletes_only_the_source_objects_and_leaves_no_probe_behind()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_purge_of_separate_storage_deletes_only_the_source_objects_and_leaves_no_probe_behind));
        var oldStore = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        var currentStore = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        oldStore[("plugin", "a")] = [1];
        oldStore[("plugin", "b")] = [2];
        currentStore[("plugin", "a")] = [1];
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["old"] = new MapObjectStorageBackend(oldStore),
            ["current"] = new MapObjectStorageBackend(currentStore),
        };
        var h = Build(db, backends: backends);
        await h.Admin.AddProviderAsync(Cold("old"));
        await h.Admin.AddProviderAsync(Cold("current", "bucket-b"));
        await SetActiveAsync(h, "current");
        await InsertMigrationAsync(h, "old", "current", ObjectStorageMigrationStatus.Done);

        var deleted = await h.Admin.PurgeOldBackendAsync();

        deleted.Should().Be(2);
        oldStore.Should().BeEmpty();
        currentStore.Keys.Should().Equal(("plugin", "a"));
    }

    [Fact]
    public async Task Every_provider_change_and_switch_is_refused_while_builds_are_mixed_and_allowed_once_they_agree()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Every_provider_change_and_switch_is_refused_while_builds_are_mixed_and_allowed_once_they_agree));
        var consensus = Substitute.For<IHostBuildConsensus>();
        var h = Build(db, consensus: consensus);
        await h.Admin.AddProviderAsync(Cold("s3"));
        await h.Admin.AddProviderAsync(Cold("idle", "bucket-b"));
        consensus.FindSplitAsync(Arg.Any<CancellationToken>()).Returns(new HostBuildSplit("builds differ"));

        (await RefusalOf(() => h.Admin.AddProviderAsync(Cold("fresh", "bucket-c")))).Code.Should().Be("storage_mixed_fleet");
        (await RefusalOf(() => h.Admin.UpdateProviderAsync("idle", Cold("idle", "bucket-b", secret: "x")))).Code.Should().Be("storage_mixed_fleet");
        (await RefusalOf(() => h.Admin.RemoveProviderAsync("idle"))).Code.Should().Be("storage_mixed_fleet");
        (await RefusalOf(() => h.Admin.StartSwitchAsync(new SwitchBackendRequest("s3", true)))).Code.Should().Be("storage_mixed_fleet");

        consensus.FindSplitAsync(Arg.Any<CancellationToken>()).Returns((HostBuildSplit?)null);
        var started = await h.Admin.StartSwitchAsync(new SwitchBackendRequest("s3", true));
        started.MigrationId.Should().NotBeEmpty();
    }

    private static ObjectStorageProviderDefinition ManagedCold(string name = "cold", string bucket = "bucket-a") => new()
    {
        Name = name, Kind = ObjectStorageProviderKind.S3, Bucket = bucket, AccessKey = "ak", SecretKey = "top-secret",
        Origin = ObjectStorageProviderOrigin.Managed,
    };

    private static ObjectStorageConfig ManagedList(params ObjectStorageProviderDefinition[] providers) =>
        ObjectStorageProviderCatalog.Compose(providers);

    [Fact]
    public async Task A_managed_installation_lists_the_declared_providers_refuses_list_edits_and_still_switches()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_managed_installation_lists_the_declared_providers_refuses_list_edits_and_still_switches));
        var h = Build(db, managed: ManagedList(ManagedCold()));

        var state = await h.Admin.GetBackendStateAsync();
        state.Providers.Select(p => (p.Name, p.Origin)).Should().Equal(("db", "builtIn"), ("cold", "managed"));
        state.Providers.Single(p => p.Name == "cold").SecretKeySet.Should().BeTrue();
        (await h.Admin.Invoking(a => a.AddProviderAsync(Cold("other", "bucket-b"))).Should().ThrowAsync<FeatureManagedException>())
            .Which.Feature.Should().Be(FeatureKeys.ObjectStorage);
        await h.Admin.Invoking(a => a.UpdateProviderAsync("cold", Cold())).Should().ThrowAsync<FeatureManagedException>();
        await h.Admin.Invoking(a => a.RemoveProviderAsync("cold")).Should().ThrowAsync<FeatureManagedException>();

        var started = await h.Admin.StartSwitchAsync(new SwitchBackendRequest("cold", true));

        (await h.Admin.GetMigrationStateAsync()).Id.Should().Be(started.MigrationId);
    }

    [Fact]
    public async Task A_managed_installation_ignores_the_stored_provider_rows()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_managed_installation_ignores_the_stored_provider_rows));
        await Build(db).Admin.AddProviderAsync(Cold("stored"));
        var h = Build(db, managed: ManagedList(ManagedCold()));

        (await h.Admin.GetBackendStateAsync()).Providers.Select(p => p.Name).Should().Equal("db", "cold");
        (await RefusalOf(() => h.Admin.StartSwitchAsync(new SwitchBackendRequest("stored", true)))).Code.Should().Be("storage_switch_unknown_provider");
    }

    [Fact]
    public async Task Boot_is_refused_when_the_managed_list_omits_the_active_provider()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Boot_is_refused_when_the_managed_list_omits_the_active_provider));
        var h = Build(db, managed: ManagedList(ManagedCold("other")));
        await SetActiveAsync(h, "cold");

        var refused = await FluentActions.Awaiting(() => ObjectStorageProviderBootCheck.EnforceAsync(h.Services))
            .Should().ThrowAsync<ManagedConfigurationException>();

        refused.Which.Reasons.Should().ContainSingle().Which.Should().Contain("'cold'");
        h.Services.GetRequiredService<ManagedObjectStorageApplier>().Apply(ManagedList(ManagedCold("other"), ManagedCold("cold", "bucket-c")));
        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);
    }

    [Fact]
    public async Task Boot_is_refused_when_the_managed_list_omits_the_target_of_a_running_migration()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Boot_is_refused_when_the_managed_list_omits_the_target_of_a_running_migration));
        var h = Build(db, managed: ManagedList(ManagedCold("other")));
        await InsertMigrationAsync(h, "db", "cold", ObjectStorageMigrationStatus.Copying);

        var refused = await FluentActions.Awaiting(() => ObjectStorageProviderBootCheck.EnforceAsync(h.Services))
            .Should().ThrowAsync<ManagedConfigurationException>();

        refused.Which.Reasons.Should().ContainSingle().Which.Should().Contain("'cold'").And.Contain("running migration");
    }

    [Fact]
    public async Task A_list_change_that_drops_the_active_provider_after_boot_is_refused_and_the_last_list_stays()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_list_change_that_drops_the_active_provider_after_boot_is_refused_and_the_last_list_stays));
        var original = ManagedList(ManagedCold(), ManagedCold("other", "bucket-b"));
        var h = Build(db, managed: original);
        await SetActiveAsync(h, "cold");
        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);
        var applier = h.Services.GetRequiredService<ManagedObjectStorageApplier>();
        var catalog = h.Services.GetRequiredService<ObjectStorageProviderCatalog>();

        var dropped = () => applier.Apply(ManagedList(ManagedCold("other", "bucket-b")));

        dropped.Should().Throw<ManagedChangeRefusedException>().Which.Reason.Should().Contain("'cold'");
        catalog.Current.Should().BeSameAs(original);
        var kept = ManagedList(ManagedCold("renamed-bucket", "bucket-z"), ManagedCold());
        applier.Apply(kept);
        catalog.Current.Should().BeSameAs(kept);
    }

    [Fact]
    public async Task A_list_change_that_moves_the_active_bucket_after_boot_is_refused_without_the_new_location_in_the_reason()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_list_change_that_moves_the_active_bucket_after_boot_is_refused_without_the_new_location_in_the_reason));
        var original = ManagedList(ManagedCold());
        var h = Build(db, managed: original);
        await SetActiveAsync(h, "cold");
        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);
        var applier = h.Services.GetRequiredService<ManagedObjectStorageApplier>();

        var moved = () => applier.Apply(ManagedList(ManagedCold(bucket: "secret-bucket-z")));

        var reason = moved.Should().Throw<ManagedChangeRefusedException>().Which.Reason;
        reason.Should().Contain("storage_provider_location_locked").And.Contain("'cold'").And.NotContain("secret-bucket-z");
        h.Services.GetRequiredService<ObjectStorageProviderCatalog>().Current.Should().BeSameAs(original);
    }

    [Fact]
    public async Task A_list_change_that_moves_the_unpurged_source_is_refused_so_the_purge_still_empties_only_the_old_location()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_list_change_that_moves_the_unpurged_source_is_refused_so_the_purge_still_empties_only_the_old_location));
        var oldStore = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        oldStore[("plugin", "a")] = [1];
        var currentStore = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        currentStore[("plugin", "a")] = [1];
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["old"] = new MapObjectStorageBackend(oldStore),
            ["cold"] = new MapObjectStorageBackend(currentStore),
        };
        var original = ManagedList(ManagedCold("old", "bucket-o"), ManagedCold("cold", "bucket-c"));
        var h = Build(db, managed: original, backends: backends);
        await SetActiveAsync(h, "cold");
        await InsertMigrationAsync(h, "old", "cold", ObjectStorageMigrationStatus.Done);
        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);
        var applier = h.Services.GetRequiredService<ManagedObjectStorageApplier>();

        var moved = () => applier.Apply(ManagedList(ManagedCold("old", "bucket-c2"), ManagedCold("cold", "bucket-c")));

        moved.Should().Throw<ManagedChangeRefusedException>().Which.Reason.Should().Contain("storage_provider_purge_pending");
        h.Services.GetRequiredService<ObjectStorageProviderCatalog>().Find("old")!.Bucket.Should().Be("bucket-o");
        (await h.Admin.PurgeOldBackendAsync()).Should().Be(1);
        oldStore.Should().BeEmpty();
        currentStore.Keys.Should().Equal(("plugin", "a"));
    }

    [Fact]
    public async Task A_list_change_waits_for_nothing_and_is_deferred_while_another_storage_change_holds_the_migration_mutex()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_list_change_waits_for_nothing_and_is_deferred_while_another_storage_change_holds_the_migration_mutex));
        var original = ManagedList(ManagedCold());
        var h = Build(db, managed: original);
        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);
        var applier = h.Services.GetRequiredService<ManagedObjectStorageApplier>();
        var catalog = h.Services.GetRequiredService<ObjectStorageProviderCatalog>();
        var next = ManagedList(ManagedCold(), ManagedCold("extra", "bucket-e"));

        using (var holder = h.Services.CreateScope())
        {
            var holderDb = holder.ServiceProvider.GetRequiredService<ReeveDbContext>();
            await using var tx = await holderDb.Database.BeginTransactionAsync();
            (await ObjectStorageAuthority.TryTakeMigrationMutexAsync(holderDb, CancellationToken.None)).Should().BeTrue();

            var busy = () => applier.Apply(next);

            busy.Should().Throw<ManagedChangeDeferredException>().Which.Reason.Should().Contain("another storage change");
            catalog.Current.Should().BeSameAs(original);
        }

        applier.Apply(next);
        catalog.Current.Should().BeSameAs(next);
    }

    private static async Task<IReadOnlyDictionary<string, ProviderLocation>> RecordedAsync(Harness h)
    {
        using var scope = h.Services.CreateScope();
        return await ProviderLocationLedger.ReadAsync(scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), CancellationToken.None);
    }

    [Fact]
    public async Task The_first_boot_records_the_location_of_the_active_provider_without_any_secret()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(The_first_boot_records_the_location_of_the_active_provider_without_any_secret));
        var h = Build(db, managed: ManagedList(ManagedCold(), ManagedCold("spare", "bucket-s")));
        await SetActiveAsync(h, "cold");
        (await RecordedAsync(h)).Should().BeEmpty();

        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);

        var recorded = await RecordedAsync(h);
        recorded.Keys.Should().Equal("cold");
        recorded["cold"].Bucket.Should().Be("bucket-a");
        using var scope = h.Services.CreateScope();
        var raw = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().RuntimeSettings.AsNoTracking()
            .Where(r => r.Category == "object_storage" && r.Key == "provider_locations").Select(r => r.Value).SingleAsync();
        raw.Should().NotContain("top-secret").And.NotContain("ak");
    }

    [Theory]
    [InlineData("\"not-a-record\"")]
    [InlineData("{\"cold\":{\"kind\":\"Nothing\"}}")]
    public async Task A_corrupt_location_record_stops_the_host_and_is_not_rebuilt_from_the_file(string corrupt)
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_corrupt_location_record_stops_the_host_and_is_not_rebuilt_from_the_file) + corrupt.Length);
        var h = Build(db, managed: ManagedList(ManagedCold()));
        await SetActiveAsync(h, "cold");
        using (var scope = h.Services.CreateScope())
        {
            await ProviderLocationLedger.UpsertAsync(
                scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), ProviderLocationLedger.Key, corrupt, DateTimeOffset.UtcNow, CancellationToken.None);
        }

        var refused = await FluentActions.Awaiting(() => ObjectStorageProviderBootCheck.EnforceAsync(h.Services))
            .Should().ThrowAsync<ManagedConfigurationException>();

        refused.Which.Reasons.Should().ContainSingle().Which.Should().Contain(ProviderLocationLedger.CorruptCode);
        var read = async () => await RecordedAsync(h);
        (await read.Should().ThrowAsync<StorageProviderRefusedException>()).Which.Code.Should().Be(ProviderLocationLedger.CorruptCode);
    }

    [Fact]
    public async Task A_restart_with_the_active_bucket_moved_in_the_file_stops_the_host_and_an_unmoved_restart_boots()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_restart_with_the_active_bucket_moved_in_the_file_stops_the_host_and_an_unmoved_restart_boots));
        var first = Build(db, managed: ManagedList(ManagedCold()));
        await SetActiveAsync(first, "cold");
        await ObjectStorageProviderBootCheck.EnforceAsync(first.Services);

        var rotated = ManagedCold();
        var restartedRotated = Build(db, managed: ManagedList(rotated with { SecretKey = "rotated" }));
        await ObjectStorageProviderBootCheck.EnforceAsync(restartedRotated.Services);
        var moved = Build(db, managed: ManagedList(ManagedCold(bucket: "secret-bucket-z")));

        var refused = await FluentActions.Awaiting(() => ObjectStorageProviderBootCheck.EnforceAsync(moved.Services))
            .Should().ThrowAsync<ManagedConfigurationException>();

        refused.Which.Reasons.Should().ContainSingle().Which.Should().Contain("storage_provider_location_locked").And.Contain("'cold'").And.NotContain("secret-bucket-z");
    }

    [Fact]
    public async Task A_restart_with_the_unpurged_source_moved_stops_the_host_and_the_purge_never_touches_the_new_location()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_restart_with_the_unpurged_source_moved_stops_the_host_and_the_purge_never_touches_the_new_location));
        var oldStore = new System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Key), byte[]>();
        oldStore[("plugin", "a")] = [1];
        var backends = new Dictionary<string, IObjectStorageBackend>
        {
            ["old"] = new MapObjectStorageBackend(oldStore),
            ["cold"] = new MapObjectStorageBackend(new()),
        };
        var first = Build(db, managed: ManagedList(ManagedCold("old", "bucket-o"), ManagedCold("cold", "bucket-c")), backends: backends);
        await SetActiveAsync(first, "cold");
        await InsertMigrationAsync(first, "old", "cold", ObjectStorageMigrationStatus.Done);
        await ObjectStorageProviderBootCheck.EnforceAsync(first.Services);
        var moved = Build(db, managed: ManagedList(ManagedCold("old", "bucket-elsewhere"), ManagedCold("cold", "bucket-c")));

        var refused = await FluentActions.Awaiting(() => ObjectStorageProviderBootCheck.EnforceAsync(moved.Services))
            .Should().ThrowAsync<ManagedConfigurationException>();

        refused.Which.Reasons.Should().ContainSingle().Which.Should().Contain("storage_provider_purge_pending").And.Contain("'old'");
        (await first.Admin.PurgeOldBackendAsync()).Should().Be(1);
        oldStore.Should().BeEmpty();
        (await RecordedAsync(first)).Keys.Should().Equal("cold");
        var afterPurge = Build(db, managed: ManagedList(ManagedCold("old", "bucket-elsewhere"), ManagedCold("cold", "bucket-c")));
        await ObjectStorageProviderBootCheck.EnforceAsync(afterPurge.Services);
    }

    [Fact]
    public async Task A_switch_records_the_target_in_its_own_transaction_so_a_restart_cannot_move_it_while_it_runs()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_switch_records_the_target_in_its_own_transaction_so_a_restart_cannot_move_it_while_it_runs));
        var first = Build(db, managed: ManagedList(ManagedCold()));
        await ObjectStorageProviderBootCheck.EnforceAsync(first.Services);

        await first.Admin.StartSwitchAsync(new SwitchBackendRequest("cold", true));

        (await RecordedAsync(first)).Keys.Should().Equal("cold");
        var moved = Build(db, managed: ManagedList(ManagedCold(bucket: "bucket-z")));
        var refused = await FluentActions.Awaiting(() => ObjectStorageProviderBootCheck.EnforceAsync(moved.Services))
            .Should().ThrowAsync<ManagedConfigurationException>();
        refused.Which.Reasons.Should().ContainSingle().Which.Should().Contain("storage_provider_migration_target");
    }

    [Fact]
    public async Task Database_mode_backfills_from_the_stored_rows_records_a_switch_and_still_boots_after_a_restart()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Database_mode_backfills_from_the_stored_rows_records_a_switch_and_still_boots_after_a_restart));
        var h = Build(db);
        await h.Admin.AddProviderAsync(Cold());
        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);
        (await RecordedAsync(h)).Should().BeEmpty();

        await h.Admin.StartSwitchAsync(new SwitchBackendRequest("cold", true));

        (await RecordedAsync(h)).Keys.Should().Equal("cold");
        await ObjectStorageProviderBootCheck.EnforceAsync(Build(db).Services);
        (await RefusalOf(() => h.Admin.UpdateProviderAsync("cold", Cold(bucket: "bucket-z")))).Code.Should().Be("storage_provider_migration_target");
    }

    private static async Task MoveStoredBucketAsync(Harness h, string name, string bucket)
    {
        using var scope = h.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.ObjectStorageProviders.SingleAsync(p => p.Name == name);
        row.Settings = ObjectStorageProviderStorage.EncodeSettings(new ObjectStorageProviderDefinition
        {
            Name = name, Kind = ObjectStorageProviderKind.S3, Bucket = bucket, Region = "eu-west-1", AccessKey = "ak", Prefix = "p",
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Database_mode_boot_persists_the_location_of_the_active_provider_it_recorded()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Database_mode_boot_persists_the_location_of_the_active_provider_it_recorded));
        var h = Build(db);
        await h.Admin.AddProviderAsync(Cold());
        await SetActiveAsync(h, "cold");
        (await RecordedAsync(h)).Should().BeEmpty();

        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);

        var recorded = await RecordedAsync(h);
        recorded.Keys.Should().Equal("cold");
        recorded["cold"].Bucket.Should().Be("bucket-a");
    }

    [Fact]
    public async Task Database_mode_boot_is_refused_when_a_stored_provider_that_holds_data_moved_since_the_last_start()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Database_mode_boot_is_refused_when_a_stored_provider_that_holds_data_moved_since_the_last_start));
        var h = Build(db);
        await h.Admin.AddProviderAsync(Cold());
        await SetActiveAsync(h, "cold");
        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);
        await MoveStoredBucketAsync(h, "cold", "secret-bucket-z");

        var refused = await FluentActions.Awaiting(() => ObjectStorageProviderBootCheck.EnforceAsync(h.Services))
            .Should().ThrowAsync<ManagedConfigurationException>();

        refused.Which.Feature.Should().Be(FeatureKeys.ObjectStorage);
        refused.Which.Reasons.Should().ContainSingle().Which.Should().Contain("storage_provider_location_locked").And.Contain("'cold'").And.NotContain("secret-bucket-z");
        (await RecordedAsync(h))["cold"].Bucket.Should().Be("bucket-a");
    }

    [Fact]
    public async Task Database_mode_boot_does_not_require_the_target_of_a_running_migration_to_be_defined()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Database_mode_boot_does_not_require_the_target_of_a_running_migration_to_be_defined));
        var h = Build(db);
        await InsertMigrationAsync(h, "db", "ghost", ObjectStorageMigrationStatus.Copying);

        await FluentActions.Awaiting(() => ObjectStorageProviderBootCheck.EnforceAsync(h.Services)).Should().NotThrowAsync();
    }

    private static async Task InsertRawSettingAsync(Harness h, string key, string value, string category = "object_storage")
    {
        using var scope = h.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.RuntimeSettings.Add(new RuntimeSettingsEntity
        {
            Category = category, Key = key, Value = value, Sensitive = false, UpdatedUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Database_mode_boot_reads_the_active_provider_from_its_own_setting_and_not_from_a_neighbour_or_another_category()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Database_mode_boot_reads_the_active_provider_from_its_own_setting_and_not_from_a_neighbour_or_another_category));
        var h = Build(db);
        await InsertRawSettingAsync(h, "a_neighbouring_key", "\"decoy\"");
        await InsertRawSettingAsync(h, "active_backend", "\"decoy-category\"", category: "another_category");
        await h.Admin.AddProviderAsync(Cold());
        await SetActiveAsync(h, "cold");

        await ObjectStorageProviderBootCheck.EnforceAsync(h.Services);

        (await RecordedAsync(h)).Keys.Should().Equal("cold");
    }
}
