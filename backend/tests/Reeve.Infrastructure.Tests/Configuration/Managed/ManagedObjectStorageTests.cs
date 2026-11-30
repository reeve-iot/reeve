using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

public sealed class ManagedObjectStorageTests
{
    private static ManagedObjectStorageProviderOptions S3(string name = "cold", string bucket = "bucket-a", string? prefix = null) => new()
    {
        Name = name, Kind = "S3", Bucket = bucket, AccessKey = "ak", SecretKey = "sk", Prefix = prefix,
    };

    private static ManagedObjectStorageProviderOptions Fs(string name = "fs", string root = "/data/a") => new()
    {
        Name = name, Kind = "Filesystem", RootPath = root,
    };

    private static IReadOnlyList<string> Problems(params ManagedObjectStorageProviderOptions[] providers) =>
        ManagedObjectStorage.Validate(new ManagedObjectStorageOptions { Providers = [.. providers] });

    [Fact]
    public void A_list_of_valid_providers_of_both_kinds_passes()
    {
        Problems(Fs(), S3("s3"), S3("archive", "bucket-b")).Should().BeEmpty();
    }

    [Fact]
    public void An_empty_list_is_valid_and_leaves_only_the_database_provider()
    {
        var built = ManagedObjectStorage.Build(new ManagedObjectStorageOptions());

        built.Providers.Select(p => p.Name).Should().Equal("db");
    }

    [Fact]
    public void The_name_db_is_refused_as_reserved()
    {
        Problems(S3("db")).Should().ContainSingle().Which.Should().StartWith("Providers:0:Name").And.Contain("reserved");
    }

    [Theory]
    [InlineData("Upper")]
    [InlineData("has space")]
    [InlineData("under_score")]
    [InlineData("")]
    [InlineData(null)]
    public void A_name_that_is_not_a_slug_is_refused(string? name)
    {
        Problems(S3(name!)).Should().ContainSingle().Which.Should().StartWith("Providers:0:Name");
    }

    [Fact]
    public void A_repeated_name_is_refused_at_the_second_occurrence()
    {
        Problems(S3("cold"), S3("cold", "other")).Should().ContainSingle().Which.Should().StartWith("Providers:1:Name").And.Contain("repeats");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Database")]
    [InlineData("Ftp")]
    public void A_kind_other_than_filesystem_or_s3_is_refused(string? kind)
    {
        var provider = S3();
        provider.Kind = kind;

        Problems(provider).Should().ContainSingle().Which.Should().StartWith("Providers:0:Kind");
    }

    [Fact]
    public void The_names_fs_and_s3_keep_the_kind_they_had_before()
    {
        Problems(S3("fs")).Should().ContainSingle().Which.Should().StartWith("Providers:0:Name");
        Problems(Fs("s3")).Should().ContainSingle().Which.Should().StartWith("Providers:0:Name");
    }

    [Fact]
    public void A_filesystem_provider_needs_an_absolute_root_path_and_no_s3_settings()
    {
        Problems(Fs(root: "relative/path")).Should().ContainSingle().Which.Should().StartWith("Providers:0:RootPath");
        Problems(Fs(root: " ")).Should().ContainSingle().Which.Should().StartWith("Providers:0:RootPath");
        var withBucket = Fs();
        withBucket.Bucket = "b";
        withBucket.SecretKey = "x";
        Problems(withBucket).Should().HaveCount(2).And.Contain(problem => problem.StartsWith("Providers:0:Bucket"))
            .And.Contain(problem => problem.StartsWith("Providers:0:SecretKey"));
    }

    [Fact]
    public void A_filesystem_provider_that_gains_a_file_or_reference_secret_on_a_reload_is_refused_like_any_other_provider()
    {
        var gained = Fs();
        gained.SecretKeyRefusal = "Providers:0:SecretKey is read at start only";

        Problems(gained).Should().ContainSingle().Which.Should().Be("Providers:0:SecretKey is read at start only");
    }

    [Fact]
    public void An_s3_provider_names_each_missing_required_setting_and_refuses_a_root_path()
    {
        var incomplete = new ManagedObjectStorageProviderOptions { Name = "cold", Kind = "S3", RootPath = "/x" };

        Problems(incomplete).Should().HaveCount(4)
            .And.Contain(problem => problem.StartsWith("Providers:0:Bucket"))
            .And.Contain(problem => problem.StartsWith("Providers:0:AccessKey"))
            .And.Contain(problem => problem.StartsWith("Providers:0:SecretKey"))
            .And.Contain(problem => problem.StartsWith("Providers:0:RootPath"));
    }

    [Theory]
    [InlineData("/data/a", "/data/a/inner")]
    [InlineData("/data/a", "/data/a")]
    public void Two_filesystem_providers_may_not_reach_the_same_files(string first, string second)
    {
        Problems(Fs("one", first), Fs("two", second)).Should().ContainSingle().Which.Should().Contain("Providers:1").And.Contain("share storage");
    }

    [Fact]
    public void Two_buckets_may_not_overlap_but_apart_prefixes_may_coexist()
    {
        Problems(S3("one", "b", "p"), S3("two", "b", "p/inner")).Should().ContainSingle().Which.Should().Contain("share storage");
        Problems(S3("one", "b", "p"), S3("two", "b", "q")).Should().BeEmpty();
    }

    [Fact]
    public void A_reason_never_carries_a_secret_value_nor_a_path_or_bucket_value()
    {
        var provider = new ManagedObjectStorageProviderOptions
        {
            Name = "Bad Name", Kind = "S3", Bucket = "secret-bucket", AccessKey = "AKIA-VALUE", SecretKey = "super-secret-value", RootPath = "/secret/path",
        };

        var problems = string.Join(" | ", Problems(provider));

        problems.Should().NotContain("super-secret-value").And.NotContain("AKIA-VALUE").And.NotContain("secret-bucket").And.NotContain("/secret/path");
    }

    [Theory]
    [InlineData("s3", "S3")]
    [InlineData(" S3 ", "S3")]
    [InlineData("filesystem", "Filesystem")]
    [InlineData("FILESYSTEM", "Filesystem")]
    public void The_kind_is_read_whatever_its_case_and_padding(string written, string expected)
    {
        var provider = expected == "S3" ? S3("x") : Fs("x");
        provider.Kind = written;

        Problems(provider).Should().BeEmpty();
        ManagedObjectStorage.Build(new ManagedObjectStorageOptions { Providers = [provider] }).Find("x")!.Kind.ToString().Should().Be(expected);
    }

    [Fact]
    public void An_unknown_kind_is_the_only_problem_of_its_provider()
    {
        Problems(new ManagedObjectStorageProviderOptions { Name = "x", Kind = "Ftp" }).Should().ContainSingle().Which.Should().StartWith("Providers:0:Kind");
    }

    [Fact]
    public void An_s3_provider_reads_its_region_and_path_style_and_defaults_them_when_unset()
    {
        var set = S3("set");
        set.Region = " eu-west-2 ";
        set.ForcePathStyle = true;
        var blank = S3("blank", "bucket-b");
        blank.Region = "  ";
        blank.ForcePathStyle = false;
        var unset = S3("unset", "bucket-c");

        var built = ManagedObjectStorage.Build(new ManagedObjectStorageOptions { Providers = [set, blank, unset] });

        built.Find("set")!.Region.Should().Be("eu-west-2");
        built.Find("set")!.ForcePathStyle.Should().BeTrue();
        built.Find("blank")!.Region.Should().Be(ManagedObjectStorage.DefaultRegion);
        built.Find("blank")!.ForcePathStyle.Should().BeFalse();
        built.Find("unset")!.Region.Should().Be(ManagedObjectStorage.DefaultRegion);
        built.Find("unset")!.ForcePathStyle.Should().BeFalse();
    }

    [Fact]
    public void A_reload_that_changes_the_kind_of_the_active_provider_is_refused_as_invalid_settings_and_not_as_a_removal()
    {
        var installed = List(S3("cold"));

        ManagedObjectStorage.Refusals(Context(installed, "cold"), ProviderLocationLedger.Empty, List(Fs("cold")))
            .Should().ContainSingle().Which.Should().Contain("storage_provider_settings_invalid").And.NotContain("storage_provider_active");
    }

    [Fact]
    public void A_scalar_list_entry_is_refused_at_its_own_position_and_no_entry_receives_the_secret_of_another()
    {
        var section = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ObjectStorage:Providers:0"] = "not-a-provider",
                ["ObjectStorage:Providers:1:Name"] = "cold",
                ["ObjectStorage:Providers:1:Kind"] = "S3",
                ["ObjectStorage:Providers:1:SecretKey"] = "sk",
                ["ObjectStorage:Providers:2:Name"] = "other",
                ["ObjectStorage:Providers:2:Kind"] = "S3",
            })
            .Build().GetSection("ObjectStorage");

        var options = ManagedObjectStorage.Bind(section, new ManagedSecretBindings());

        options.Providers.Should().HaveCount(3);
        options.Providers[1].SecretKey.Should().Be("sk");
        options.Providers[2].SecretKey.Should().BeNull();
        ManagedObjectStorage.Validate(options).Should().Contain(problem => problem.StartsWith("Providers:0:"));
    }

    [Fact]
    public void Build_lists_the_database_provider_first_then_the_declared_ones_by_name_marked_managed()
    {
        var built = ManagedObjectStorage.Build(new ManagedObjectStorageOptions { Providers = [S3("zeta"), Fs("fs"), S3("alpha", "b2")] });

        built.Providers.Select(p => p.Name).Should().Equal("db", "alpha", "fs", "zeta");
        built.Providers.Skip(1).Should().NotBeEmpty().And.OnlyContain(p => p.Origin == ObjectStorageProviderOrigin.Managed);
        built.Find("alpha")!.Region.Should().Be("us-east-1", "a provider without a region reads as the default region");
        built.Find("alpha")!.SecretKey.Should().Be("sk");
    }

    private static ProviderRuleContext Context(
        ObjectStorageConfig installed, string active = "db", ProviderMigration? latest = null) =>
        new(installed.Providers, active, latest);

    private static ObjectStorageConfig List(params ManagedObjectStorageProviderOptions[] providers) =>
        ManagedObjectStorage.Build(new ManagedObjectStorageOptions { Providers = [.. providers] });

    private static readonly ProviderRuleContext Boot = new([ObjectStorageProviderDefinition.BuiltInDatabase], "db", null);

    [Fact]
    public void At_boot_the_list_must_hold_the_active_provider_the_running_target_and_the_unpurged_source()
    {
        var list = List(S3("cold"));

        ManagedObjectStorage.Refusals(Boot, ProviderLocationLedger.Empty, list).Should().BeEmpty();
        ManagedObjectStorage.Refusals(Boot with { ActiveProvider = "cold", LatestMigration = new("db", "cold", ObjectStorageMigrationStatus.Copying) }, ProviderLocationLedger.Empty, list).Should().BeEmpty();
        ManagedObjectStorage.Refusals(Boot with { ActiveProvider = "gone" }, ProviderLocationLedger.Empty, list).Should().ContainSingle().Which.Should().Contain("'gone'").And.Contain("active");
        ManagedObjectStorage.Refusals(Boot with { LatestMigration = new("db", "target", ObjectStorageMigrationStatus.Copying) }, ProviderLocationLedger.Empty, list)
            .Should().ContainSingle().Which.Should().Contain("'target'").And.Contain("running migration");
        ManagedObjectStorage.Refusals(Boot with { LatestMigration = new("old", "db", ObjectStorageMigrationStatus.Done) }, ProviderLocationLedger.Empty, list)
            .Should().ContainSingle().Which.Should().Contain("'old'").And.Contain("not been purged");
    }

    [Fact]
    public void A_reload_that_moves_the_bucket_of_the_active_provider_is_refused_naming_the_provider_and_the_rule_without_values()
    {
        var installed = List(S3("cold", "bucket-a"));

        var refusals = ManagedObjectStorage.Refusals(Context(installed, "cold"), ProviderLocationLedger.Empty, List(S3("cold", "secret-bucket-b")));

        refusals.Should().ContainSingle().Which.Should().Contain("storage_provider_location_locked").And.Contain("'cold'")
            .And.NotContain("secret-bucket-b").And.NotContain("bucket-a").And.NotContain("sk");
    }

    [Fact]
    public void A_reload_may_rotate_credentials_and_region_of_the_active_provider()
    {
        var installed = List(S3("cold"));
        var rotated = S3("cold");
        rotated.SecretKey = "new-sk";
        rotated.Region = "eu-west-1";

        ManagedObjectStorage.Refusals(Context(installed, "cold"), ProviderLocationLedger.Empty, List(rotated)).Should().BeEmpty();
    }

    [Fact]
    public void A_reload_that_edits_the_target_of_a_running_migration_is_refused()
    {
        var installed = List(S3("cold"));

        ManagedObjectStorage.Refusals(Context(installed, "db", new("db", "cold", ObjectStorageMigrationStatus.Copying)), ProviderLocationLedger.Empty, List(S3("cold", "bucket-b")))
            .Should().ContainSingle().Which.Should().Contain("storage_provider_migration_target");
    }

    [Fact]
    public void A_reload_that_moves_the_unpurged_source_of_a_finished_migration_is_refused_so_a_purge_cannot_reach_the_new_location()
    {
        var installed = List(S3("old"), S3("cold", "bucket-b"));
        var context = Context(installed, "cold", new("old", "cold", ObjectStorageMigrationStatus.Done));

        ManagedObjectStorage.Refusals(context, ProviderLocationLedger.Empty, List(S3("old", "bucket-z"), S3("cold", "bucket-b")))
            .Should().ContainSingle().Which.Should().Contain("storage_provider_purge_pending").And.Contain("'old'");
        ManagedObjectStorage.Refusals(context with { LatestMigration = new("old", "cold", ObjectStorageMigrationStatus.Done, Purged: true) }, ProviderLocationLedger.Empty, List(S3("old", "bucket-z"), S3("cold", "bucket-b")))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("cold", "storage_provider_active")]
    [InlineData("target", "storage_provider_in_migration")]
    [InlineData("old", "storage_provider_purge_pending")]
    public void A_reload_that_removes_a_provider_the_state_still_needs_is_refused(string removed, string code)
    {
        var all = new[] { S3("cold"), S3("target", "bucket-t"), S3("old", "bucket-o") };
        var migration = removed switch
        {
            "target" => new ProviderMigration("cold", "target", ObjectStorageMigrationStatus.Copying),
            "old" => new ProviderMigration("old", "cold", ObjectStorageMigrationStatus.Done),
            _ => null,
        };
        var context = Context(List(all), "cold", migration);

        ManagedObjectStorage.Refusals(context, ProviderLocationLedger.Empty, List(all.Where(p => p.Name != removed).ToArray()))
            .Should().ContainSingle().Which.Should().Contain(code);
    }

    [Fact]
    public void A_reload_that_adds_inserts_or_edits_unlocked_providers_is_accepted()
    {
        var installed = List(S3("cold"), S3("spare", "bucket-s"));

        ManagedObjectStorage.Refusals(Context(installed, "cold"), ProviderLocationLedger.Empty, List(S3("cold"), S3("spare", "bucket-moved"), S3("extra", "bucket-e")))
            .Should().BeEmpty();
        ManagedObjectStorage.Refusals(Context(installed, "cold"), ProviderLocationLedger.Empty, List(S3("cold"))).Should().BeEmpty();
    }

    [Fact]
    public void A_reload_that_swaps_the_locations_of_two_unlocked_providers_is_not_mistaken_for_an_overlap()
    {
        var installed = List(S3("a", "bucket-a"), S3("b", "bucket-b"));

        ManagedObjectStorage.Refusals(Context(installed), ProviderLocationLedger.Empty, List(S3("a", "bucket-b"), S3("b", "bucket-a"))).Should().BeEmpty();
    }

    private static IReadOnlyDictionary<string, ProviderLocation> Recorded(params ObjectStorageProviderDefinition[] providers) =>
        providers.ToDictionary(p => p.Name, ProviderLocation.Of);

    [Fact]
    public void A_restart_whose_file_moved_the_active_bucket_is_refused_from_the_recorded_location_alone()
    {
        var recorded = Recorded(List(S3("cold", "bucket-a")).Find("cold")!);

        var refusals = ManagedObjectStorage.Refusals(Boot with { ActiveProvider = "cold" }, recorded, List(S3("cold", "secret-bucket-b")));

        refusals.Should().ContainSingle().Which.Should().Contain("storage_provider_location_locked").And.Contain("'cold'").And.NotContain("secret-bucket-b");
    }

    [Fact]
    public void A_restart_whose_file_moved_the_unpurged_source_is_refused_and_a_purged_source_may_move()
    {
        var recorded = Recorded(List(S3("old", "bucket-o")).Find("old")!);
        var awaiting = Boot with { ActiveProvider = "cold", LatestMigration = new("old", "cold", ObjectStorageMigrationStatus.Done) };

        ManagedObjectStorage.Refusals(awaiting, recorded, List(S3("old", "bucket-z"), S3("cold", "bucket-c")))
            .Should().ContainSingle().Which.Should().Contain("storage_provider_purge_pending");
        ManagedObjectStorage.Refusals(awaiting with { LatestMigration = awaiting.LatestMigration! with { Purged = true } }, recorded, List(S3("old", "bucket-z"), S3("cold", "bucket-c")))
            .Should().BeEmpty();
    }

    [Fact]
    public void A_restart_whose_file_moved_the_target_of_a_running_migration_is_refused()
    {
        var recorded = Recorded(List(S3("cold", "bucket-a")).Find("cold")!);
        var running = Boot with { LatestMigration = new("db", "cold", ObjectStorageMigrationStatus.Copying) };

        ManagedObjectStorage.Refusals(running, recorded, List(S3("cold", "bucket-b"))).Should().ContainSingle().Which.Should().Contain("storage_provider_migration_target");
        ManagedObjectStorage.Refusals(running, recorded, List(S3("cold", "bucket-a"))).Should().BeEmpty();
    }

    [Fact]
    public void A_restart_may_rotate_credentials_and_move_a_provider_that_holds_no_data()
    {
        var cold = List(S3("cold")).Find("cold")!;
        var rotated = S3("cold");
        rotated.SecretKey = "new-sk";

        ManagedObjectStorage.Refusals(Boot with { ActiveProvider = "cold" }, Recorded(cold), List(rotated)).Should().BeEmpty();
        ManagedObjectStorage.Refusals(Boot with { ActiveProvider = "cold" }, Recorded(cold, List(S3("spare", "bucket-s")).Find("spare")!), List(S3("cold"), S3("spare", "bucket-moved")))
            .Should().BeEmpty();
    }

    [Fact]
    public void A_provider_that_holds_no_data_may_change_its_kind_as_a_removal_and_an_addition()
    {
        var installed = List(Fs("spare", "/data/s"), S3("cold"));

        ManagedObjectStorage.Refusals(Context(installed, "cold"), ProviderLocationLedger.Empty, List(S3("spare", "bucket-s"), S3("cold"))).Should().BeEmpty();
        ManagedObjectStorage.Refusals(Context(installed, "cold"), ProviderLocationLedger.Empty, List(S3("spare", "bucket-s"), S3("cold", "bucket-x")))
            .Should().ContainSingle().Which.Should().Contain("storage_provider_location_locked");
    }

    [Fact]
    public void Missing_records_are_filled_from_the_declaration_for_exactly_the_providers_that_hold_data()
    {
        var declared = List(S3("old", "bucket-o"), S3("cold", "bucket-c"), S3("spare", "bucket-s"));
        var context = Boot with { ActiveProvider = "cold", LatestMigration = new("old", "cold", ObjectStorageMigrationStatus.Done) };
        var stale = Recorded(declared.Find("spare")!);

        var filled = ProviderLocationLedger.Reconciled(context, stale, declared.Find);

        filled.Keys.Should().BeEquivalentTo("old", "cold");
        filled["cold"].Should().Be(ProviderLocation.Of(declared.Find("cold")!));
        filled["cold"].ToString().Should().NotContain("sk");
    }
}

public sealed class ManagedObjectStorageLiveTests : IDisposable
{
    private readonly ManagedHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static string Document(string secret, string bucket = "bucket-a") =>
        """{ "Managed": { "ObjectStorage": { "Providers": [ { "Name": "cold", "Kind": "S3", "Bucket": "%BUCKET%", "AccessKey": "ak", "SecretKey": "%SECRET%" } ] } } }"""
            .Replace("%BUCKET%", bucket).Replace("%SECRET%", secret);

    private S3ConnectionConfig Consumer() => new S3BackendConfigReader("cold", harness.Catalog).GetConfig();

    [Fact]
    public async Task A_consumer_reads_the_managed_provider_and_follows_an_edit_of_the_file_without_a_restart()
    {
        harness.Write("storage.json", Document("first-secret"));
        harness.BootObjectStorage();
        await harness.ValidateAsync();
        Consumer().Bucket.Should().Be("bucket-a");
        Consumer().SecretKey.Should().Be("first-secret");

        harness.Write("storage.json", Document("rotated-secret", "bucket-b"));
        harness.Poll();

        Consumer().Bucket.Should().Be("bucket-b");
        Consumer().SecretKey.Should().Be("rotated-secret");
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_managed_feature_refuses_writes_by_name()
    {
        harness.Write("storage.json", Document("secret"));
        harness.BootObjectStorage();
        await harness.ValidateAsync();
        var feature = harness.Provider!.GetService(typeof(IFeatureConfig<ObjectStorageConfig>)) as IFeatureConfig<ObjectStorageConfig>;

        feature!.IsManaged.Should().BeTrue();
        var act = () => feature.EnsureWritable();

        act.Should().Throw<FeatureManagedException>().Which.Feature.Should().Be(FeatureKeys.ObjectStorage);
    }

    [Fact]
    public async Task An_invalid_edit_keeps_the_last_list_and_the_reported_reason_carries_no_secret()
    {
        harness.Write("storage.json", Document("kept-secret"));
        harness.BootObjectStorage();
        await harness.ValidateAsync();

        harness.Write("storage.json", """{ "Managed": { "ObjectStorage": { "Providers": [ { "Name": "cold", "Kind": "S3", "SecretKey": "leaky-secret-value" } ] } } }""");
        harness.Poll();

        Consumer().SecretKey.Should().Be("kept-secret");
        harness.Error!.Feature.Should().Be(FeatureKeys.ObjectStorage);
        harness.Error.Reason.Should().Contain("Providers:0:Bucket").And.NotContain("leaky-secret-value");
    }

    [Fact]
    public async Task A_misspelled_provider_key_stops_the_boot_naming_the_key()
    {
        harness.Write("storage.json", """{ "Managed": { "ObjectStorage": { "Providers": [ { "Name": "cold", "Kind": "S3", "Buckt": "b" } ] } } }""");
        harness.BootObjectStorage();

        var boot = () => harness.ValidateAsync();

        var thrown = await boot.Should().ThrowAsync<ManagedConfigurationException>();
        thrown.Which.Reasons.Should().Contain(reason => reason.Contains("Buckt"));
    }

    private static string Provider(string name, string extra) =>
        "{ \"Name\": \"" + name + "\", \"Kind\": \"S3\", \"Bucket\": \"bucket-" + name + "\", \"AccessKey\": \"ak\"" + extra + " }";

    private static string Providers(params string[] providers) =>
        "{ \"Managed\": { \"ObjectStorage\": { \"Providers\": [" + string.Join(",", providers) + "] } } }";

    private const string FileOfA = ", \"SecretKey_FILE\": \"/run/secrets/a\"";
    private const string FileOfB = ", \"SecretKey_FILE\": \"/run/secrets/b\"";

    private S3ConnectionConfig Consumer(string name) => new S3BackendConfigReader(name, harness.Catalog).GetConfig();

    private async Task BootWithFileSecretsAsync(params string[] providers)
    {
        harness.Bindings.Add(FeatureKeys.ObjectStorage, "a", "SecretKey", ManagedSecretForm.File, "/run/secrets/a", "key-of-a");
        harness.Bindings.Add(FeatureKeys.ObjectStorage, "b", "SecretKey", ManagedSecretForm.File, "/run/secrets/b", "key-of-b");
        harness.Write("storage.json", Providers(providers));
        harness.BootObjectStorage();
        await harness.ValidateAsync();
    }

    [Fact]
    public async Task A_secret_key_file_resolved_at_start_is_the_key_of_its_provider()
    {
        await BootWithFileSecretsAsync(Provider("a", FileOfA), Provider("b", FileOfB));

        Consumer("a").SecretKey.Should().Be("key-of-a");
        Consumer("b").SecretKey.Should().Be("key-of-b");
    }

    [Fact]
    public async Task Swapping_two_providers_keeps_each_boot_resolved_key_with_its_provider()
    {
        await BootWithFileSecretsAsync(Provider("a", FileOfA), Provider("b", FileOfB));

        harness.Write("storage.json", Providers(Provider("b", FileOfB), Provider("a", FileOfA)));
        harness.Poll();

        harness.Error.Should().BeNull();
        harness.Catalog.Current.Providers.Where(p => p.Name != "db").Select(p => p.Name).Should().Equal("a", "b");
        Consumer("a").SecretKey.Should().Be("key-of-a");
        Consumer("b").SecretKey.Should().Be("key-of-b");
    }

    [Fact]
    public async Task Inserting_and_removing_providers_around_a_boot_resolved_key_need_no_restart()
    {
        await BootWithFileSecretsAsync(Provider("a", ", \"SecretKey\": \"plain-a\""), Provider("b", FileOfB));

        harness.Write("storage.json", Providers(Provider("c", ", \"SecretKey\": \"key-of-c\""), Provider("a", ", \"SecretKey\": \"plain-a\""), Provider("b", FileOfB)));
        harness.Poll();
        harness.Error.Should().BeNull();
        Consumer("b").SecretKey.Should().Be("key-of-b");
        Consumer("c").SecretKey.Should().Be("key-of-c");

        harness.Write("storage.json", Providers(Provider("b", FileOfB)));
        harness.Poll();
        harness.Error.Should().BeNull();
        Consumer("b").SecretKey.Should().Be("key-of-b");
    }

    [Fact]
    public async Task A_provider_added_on_a_reload_with_a_secret_key_file_is_refused_until_a_restart_and_the_last_list_stays()
    {
        await BootWithFileSecretsAsync(Provider("a", FileOfA));

        harness.Write("storage.json", Providers(Provider("a", FileOfA), Provider("new", ", \"SecretKey_FILE\": \"/run/secrets/new\"")));
        harness.Poll();

        harness.Error.Should().NotBeNull();
        harness.Error!.Reason.Should().Contain("restart").And.Contain("new").And.NotContain("/run/secrets/new");
        harness.Catalog.Current.Find("new").Should().BeNull();
        Consumer("a").SecretKey.Should().Be("key-of-a");

        harness.Write("storage.json", Providers(Provider("a", FileOfA)));
        harness.Poll();
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_changed_secret_key_path_on_a_reload_is_refused_until_a_restart()
    {
        await BootWithFileSecretsAsync(Provider("a", FileOfA));

        harness.Write("storage.json", Providers(Provider("a", ", \"SecretKey_FILE\": \"/run/secrets/other\"")));
        harness.Poll();

        harness.Error!.Reason.Should().Contain("restart");
        Consumer("a").SecretKey.Should().Be("key-of-a");
    }

    [Fact]
    public async Task A_plain_secret_key_follows_a_reload_next_to_a_boot_resolved_one()
    {
        await BootWithFileSecretsAsync(Provider("a", FileOfA), Provider("b", ", \"SecretKey\": \"first\""));

        harness.Write("storage.json", Providers(Provider("a", FileOfA), Provider("b", ", \"SecretKey\": \"second\"")));
        harness.Poll();

        harness.Error.Should().BeNull();
        Consumer("b").SecretKey.Should().Be("second");
        Consumer("a").SecretKey.Should().Be("key-of-a");
    }

    [Fact]
    public async Task Two_providers_with_the_same_name_stop_the_boot()
    {
        harness.Bindings.Add(FeatureKeys.ObjectStorage, "a", "SecretKey", ManagedSecretForm.File, "/run/secrets/a", "key-of-a");
        harness.Write("storage.json", Providers(Provider("a", FileOfA), Provider("a", FileOfA).Replace("bucket-a", "bucket-z")));
        harness.BootObjectStorage();

        var boot = () => harness.ValidateAsync();

        var thrown = await boot.Should().ThrowAsync<ManagedConfigurationException>();
        thrown.Which.Reasons.Should().Contain(reason => reason.Contains("repeats"));
    }

    [Fact]
    public async Task A_boot_resolved_secret_key_never_appears_in_the_reported_reason()
    {
        await BootWithFileSecretsAsync(Provider("a", FileOfA));

        harness.Write("storage.json", Providers(Provider("a", FileOfA + ", \"Colour\": \"red\"")));
        harness.Poll();

        harness.Error.Should().NotBeNull();
        harness.Error!.Reason.Should().NotContain("key-of-a");
    }
}
