using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Providers;

public sealed class ObjectStorageProviderRulesTests
{
    private static ObjectStorageProviderDefinition Fs(string name, string path = "/data/a", ObjectStorageProviderOrigin origin = ObjectStorageProviderOrigin.Database) =>
        new() { Name = name, Kind = ObjectStorageProviderKind.Filesystem, RootPath = path, Origin = origin };

    private static ObjectStorageProviderDefinition S3(string name, string bucket = "bucket-a", string? endpoint = null, string? prefix = null,
        bool pathStyle = false, string region = "us-east-1", string accessKey = "ak", string? secret = "sk",
        ObjectStorageProviderOrigin origin = ObjectStorageProviderOrigin.Database) =>
        new()
        {
            Name = name, Kind = ObjectStorageProviderKind.S3, Bucket = bucket, Endpoint = endpoint, Prefix = prefix,
            ForcePathStyle = pathStyle, Region = region, AccessKey = accessKey, SecretKey = secret, Origin = origin,
        };

    private static ProviderRuleContext Context(string active = "db", string? migrationStatus = null, string source = "db", string target = "s3",
        params ObjectStorageProviderDefinition[] extra) =>
        new(
            [ObjectStorageProviderDefinition.BuiltInDatabase, .. extra],
            active,
            migrationStatus is null ? null : new ProviderMigration(source, target, migrationStatus));

    [Theory]
    [InlineData("my-bucket", null)]
    [InlineData("a", null)]
    [InlineData("fs2", null)]
    [InlineData("", ProviderRefusal.InvalidName)]
    [InlineData("-lead", ProviderRefusal.InvalidName)]
    [InlineData("Upper", ProviderRefusal.InvalidName)]
    [InlineData("has space", ProviderRefusal.InvalidName)]
    [InlineData("under_score", ProviderRefusal.InvalidName)]
    [InlineData("db", ProviderRefusal.ReservedName)]
    public void Adding_a_provider_checks_the_name(string name, ProviderRefusal? expected) =>
        ObjectStorageProviderRules.Add(Context(), Fs(name)).Should().Be(expected);

    [Fact]
    public void Adding_a_name_that_already_exists_is_refused()
    {
        var context = Context(extra: [Fs("fs"), S3("cold")]);

        ObjectStorageProviderRules.Add(context, Fs("cold")).Should().Be(ProviderRefusal.AlreadyExists);
        ObjectStorageProviderRules.Add(context, Fs("fs")).Should().Be(ProviderRefusal.AlreadyExists);
        ObjectStorageProviderRules.Add(context, Fs("other", "/data/z")).Should().BeNull();
    }

    [Fact]
    public void Adding_a_provider_needs_the_settings_of_its_kind()
    {
        var context = Context();

        ObjectStorageProviderRules.Add(context, Fs("x", path: " ")).Should().Be(ProviderRefusal.InvalidSettings);
        ObjectStorageProviderRules.Add(context, S3("x", bucket: "")).Should().Be(ProviderRefusal.InvalidSettings);
        ObjectStorageProviderRules.Add(context, S3("x", accessKey: "")).Should().Be(ProviderRefusal.InvalidSettings);
        ObjectStorageProviderRules.Add(context, S3("x", secret: null)).Should().Be(ProviderRefusal.InvalidSettings);
        ObjectStorageProviderRules.Add(context, new ObjectStorageProviderDefinition { Name = "x", Kind = ObjectStorageProviderKind.Database })
            .Should().Be(ProviderRefusal.InvalidSettings);
        ObjectStorageProviderRules.Add(context, S3("x")).Should().BeNull();
        ObjectStorageProviderRules.Add(context, Fs("x")).Should().BeNull();
    }

    [Theory]
    [InlineData("db", "db", null, ProviderRefusal.BuiltIn)]
    [InlineData("s3", "s3", null, ProviderRefusal.Active)]
    [InlineData("s3", "db", ObjectStorageMigrationStatus.Copying, ProviderRefusal.InMigration)]
    [InlineData("s3", "db", ObjectStorageMigrationStatus.Pending, ProviderRefusal.InMigration)]
    [InlineData("s3", "db", ObjectStorageMigrationStatus.Cutover, ProviderRefusal.InMigration)]
    [InlineData("s3", "db", ObjectStorageMigrationStatus.Done, null)]
    [InlineData("s3", "db", ObjectStorageMigrationStatus.Failed, null)]
    [InlineData("s3", "db", null, null)]
    [InlineData("ghost", "db", null, ProviderRefusal.NotFound)]
    public void Removing_a_provider_is_refused_while_the_installation_depends_on_it(
        string name, string active, string? migrationStatus, ProviderRefusal? expected)
    {
        var context = Context(active, migrationStatus, source: active, target: "s3", S3("s3"));

        ObjectStorageProviderRules.Remove(context, name).Should().Be(expected);
    }

    [Fact]
    public void Removing_the_target_of_a_running_migration_is_refused_and_an_unrelated_provider_is_not()
    {
        var context = Context("fs", ObjectStorageMigrationStatus.Copying, source: "fs", target: "s3", Fs("fs"), S3("s3"), S3("spare", bucket: "spare-bucket"));

        ObjectStorageProviderRules.Remove(context, "s3").Should().Be(ProviderRefusal.InMigration);
        ObjectStorageProviderRules.Remove(context, "spare").Should().BeNull();
    }

    [Fact]
    public void The_built_in_database_provider_cannot_be_edited()
    {
        ObjectStorageProviderRules.Edit(Context(), "db", Fs("db")).Should().Be(ProviderRefusal.BuiltIn);
    }

    [Fact]
    public void The_target_of_a_running_migration_cannot_be_edited_and_other_providers_can()
    {
        var context = Context("db", ObjectStorageMigrationStatus.Copying, source: "db", target: "s3", S3("s3"), S3("spare"));

        ObjectStorageProviderRules.Edit(context, "s3", S3("s3", region: "eu-west-1")).Should().Be(ProviderRefusal.TargetOfRunningMigration);
        ObjectStorageProviderRules.Edit(context, "spare", S3("spare", bucket: "elsewhere")).Should().BeNull();
    }

    [Fact]
    public void A_finished_migration_no_longer_locks_its_target()
    {
        var context = Context("s3", ObjectStorageMigrationStatus.Done, source: "db", target: "s3", S3("s3"));

        ObjectStorageProviderRules.Edit(context, "s3", S3("s3", region: "eu-west-1")).Should().BeNull();
    }

    public static TheoryData<ObjectStorageProviderDefinition, ObjectStorageProviderDefinition, ProviderRefusal?> ActiveS3Edits() => new()
    {
        { S3("s3"), S3("s3", bucket: "bucket-b"), ProviderRefusal.LocationOfActive },
        { S3("s3"), S3("s3", endpoint: "http://minio:9000"), ProviderRefusal.LocationOfActive },
        { S3("s3"), S3("s3", prefix: "reeve"), ProviderRefusal.LocationOfActive },
        { S3("s3"), S3("s3", pathStyle: true), ProviderRefusal.LocationOfActive },
        { S3("s3"), S3("s3", region: "eu-west-1"), null },
        { S3("s3"), S3("s3", accessKey: "rotated"), null },
        { S3("s3"), S3("s3", secret: "rotated"), null },
        { S3("s3", endpoint: ""), S3("s3", endpoint: null), null },
    };

    [Theory]
    [MemberData(nameof(ActiveS3Edits))]
    public void The_location_of_the_active_provider_is_fixed_but_its_credentials_and_region_are_not(
        ObjectStorageProviderDefinition before, ObjectStorageProviderDefinition after, ProviderRefusal? expected)
    {
        var context = Context("s3", extra: before);

        ObjectStorageProviderRules.Edit(context, "s3", after).Should().Be(expected);
    }

    [Fact]
    public void The_root_path_of_the_active_filesystem_provider_is_fixed_and_an_inactive_one_may_move()
    {
        var active = Context("fs", extra: Fs("fs", "/data/a"));
        var inactive = Context("db", extra: Fs("fs", "/data/a"));

        ObjectStorageProviderRules.Edit(active, "fs", Fs("fs", "/data/b")).Should().Be(ProviderRefusal.LocationOfActive);
        ObjectStorageProviderRules.Edit(inactive, "fs", Fs("fs", "/data/b")).Should().BeNull();
    }

    [Fact]
    public void Editing_cannot_change_the_kind_or_blank_out_required_settings()
    {
        var context = Context(extra: [Fs("fs"), S3("s3")]);

        ObjectStorageProviderRules.Edit(context, "fs", S3("fs")).Should().Be(ProviderRefusal.InvalidSettings);
        ObjectStorageProviderRules.Edit(context, "s3", S3("s3", bucket: "")).Should().Be(ProviderRefusal.InvalidSettings);
        ObjectStorageProviderRules.Edit(context, "ghost", Fs("ghost")).Should().Be(ProviderRefusal.NotFound);
    }

    [Theory]
    [InlineData("s3", "db", null, null)]
    [InlineData("db", "db", null, ProviderRefusal.AlreadyActive)]
    [InlineData("ghost", "db", null, ProviderRefusal.UnknownTarget)]
    [InlineData("s3", "db", ObjectStorageMigrationStatus.Copying, ProviderRefusal.MigrationRunning)]
    [InlineData("s3", "db", ObjectStorageMigrationStatus.Done, null)]
    [InlineData("s3", "db", ObjectStorageMigrationStatus.Failed, null)]
    public void Switching_needs_a_known_inactive_target_and_no_running_migration(
        string target, string active, string? migrationStatus, ProviderRefusal? expected)
    {
        var context = Context(active, migrationStatus, source: active, target: "s3", S3("s3"));

        ObjectStorageProviderRules.Switch(context, target).Should().Be(expected);
    }

    public static TheoryData<ObjectStorageProviderDefinition, ObjectStorageProviderDefinition, bool> Neighbours() => new()
    {
        { S3("a", bucket: "b"), S3("b", bucket: "b"), true },
        { S3("a", bucket: "b", prefix: "x"), S3("b", bucket: "b", prefix: "x/"), true },
        { S3("a", bucket: "b", prefix: "x"), S3("b", bucket: "b", prefix: "x/y"), true },
        { S3("a", bucket: "b", prefix: "x/y"), S3("b", bucket: "b"), true },
        { S3("a", bucket: "b", prefix: "x"), S3("b", bucket: "b", prefix: "xy"), false },
        { S3("a", bucket: "b", prefix: "x"), S3("b", bucket: "b", prefix: "y"), false },
        { S3("a", bucket: "b"), S3("b", bucket: "c"), false },
        { S3("a", bucket: "b", endpoint: "http://minio:9000/"), S3("b", bucket: "b", endpoint: "HTTP://minio:9000"), true },
        { S3("a", bucket: "b", endpoint: "http://minio:9000"), S3("b", bucket: "b", endpoint: "http://other:9000"), false },
        { S3("a", bucket: "b"), S3("b", bucket: " b "), true },
        { Fs("a", "/data/a"), Fs("b", "/data/a/"), true },
        { Fs("a", "/data/a"), Fs("b", "/data/a/inner"), true },
        { Fs("a", "/data/a/inner"), Fs("b", "/data/a"), true },
        { Fs("a", "/data/a"), Fs("b", "/data/a/../a"), true },
        { Fs("a", "/data/a"), Fs("b", "/data/ab"), false },
        { Fs("a", "/data/a"), Fs("b", "/data/b"), false },
        { Fs("a", "/data/a"), S3("b", bucket: "data"), false },
    };

    [Theory]
    [MemberData(nameof(Neighbours))]
    public void A_provider_may_not_reach_the_objects_of_another_one(
        ObjectStorageProviderDefinition existing, ObjectStorageProviderDefinition candidate, bool shared)
    {
        var context = Context(extra: existing);
        var expected = shared ? ProviderRefusal.LocationInUse : (ProviderRefusal?)null;

        ObjectStorageProviderRules.Add(context, candidate).Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(Neighbours))]
    public void Editing_a_provider_onto_the_objects_of_another_one_is_refused(
        ObjectStorageProviderDefinition existing, ObjectStorageProviderDefinition target, bool shared)
    {
        var mover = target.Kind == ObjectStorageProviderKind.S3 ? S3("mover", bucket: "elsewhere") : Fs("mover", "/data/elsewhere");
        var context = Context(extra: [existing, mover]);
        var expected = shared ? ProviderRefusal.LocationInUse : (ProviderRefusal?)null;

        ObjectStorageProviderRules.Edit(context, "mover", target with { Name = "mover" }).Should().Be(expected);
    }

    [Fact]
    public void A_provider_is_not_its_own_neighbour_when_edited_and_the_database_never_is()
    {
        var context = Context(extra: [Fs("fs", "/data/a"), S3("s3", prefix: "p")]);

        ObjectStorageProviderRules.Edit(context, "fs", Fs("fs", "/data/a/deeper")).Should().BeNull();
        ObjectStorageProviderRules.Edit(context, "s3", S3("s3", prefix: "p", region: "eu-west-1")).Should().BeNull();
        ObjectStorageProviderRules.Add(context, new ObjectStorageProviderDefinition { Name = "x", Kind = ObjectStorageProviderKind.Database })
            .Should().Be(ProviderRefusal.InvalidSettings);
    }

    [Fact]
    public void Switching_to_a_provider_that_shares_the_location_of_the_active_one_is_refused()
    {
        var shared = Context("a", extra: [S3("a", prefix: "x"), S3("b", prefix: "x/y")]);
        var apart = Context("a", extra: [S3("a", prefix: "x"), S3("b", prefix: "z")]);

        ObjectStorageProviderRules.Switch(shared, "b").Should().Be(ProviderRefusal.LocationInUse);
        ObjectStorageProviderRules.Switch(apart, "b").Should().BeNull();
    }

    [Fact]
    public void The_source_of_a_completed_migration_keeps_its_location_until_it_is_purged_but_its_credentials_can_be_fixed()
    {
        var awaiting = Context("s3", ObjectStorageMigrationStatus.Done, source: "fs", target: "s3", Fs("fs"), S3("s3"));
        var purged = awaiting with { LatestMigration = awaiting.LatestMigration! with { Purged = true } };
        var failed = Context("s3", ObjectStorageMigrationStatus.Failed, source: "fs", target: "s3", Fs("fs"), S3("s3"));

        var awaitingS3 = Context("fs", ObjectStorageMigrationStatus.Done, source: "s3", target: "fs", Fs("fs"), S3("s3"));
        var sameNameBothSides = Context("fs", ObjectStorageMigrationStatus.Done, source: "fs", target: "fs", Fs("fs"));

        ObjectStorageProviderRules.Edit(awaiting, "fs", Fs("fs", "/data/moved")).Should().Be(ProviderRefusal.PurgePending);
        ObjectStorageProviderRules.Remove(awaiting, "fs").Should().Be(ProviderRefusal.PurgePending);
        ObjectStorageProviderRules.Edit(awaitingS3, "s3", S3("s3", bucket: "elsewhere")).Should().Be(ProviderRefusal.PurgePending);
        ObjectStorageProviderRules.Edit(awaitingS3, "s3", S3("s3", accessKey: "rotated", secret: "rotated", region: "eu-west-1")).Should().BeNull();
        ObjectStorageProviderRules.Remove(sameNameBothSides, "fs").Should().Be(ProviderRefusal.Active);
        sameNameBothSides.AwaitingPurge.Should().BeNull();
        ObjectStorageProviderRules.Edit(purged, "fs", Fs("fs", "/data/moved")).Should().BeNull();
        ObjectStorageProviderRules.Remove(purged, "fs").Should().BeNull();
        ObjectStorageProviderRules.Edit(failed, "fs", Fs("fs", "/data/moved")).Should().BeNull();
        ObjectStorageProviderRules.Remove(failed, "fs").Should().BeNull();
    }

    [Fact]
    public void The_name_of_a_source_awaiting_purge_cannot_be_added_again()
    {
        var awaiting = Context("db", ObjectStorageMigrationStatus.Done, source: "s3", target: "db");

        ObjectStorageProviderRules.Add(awaiting, S3("s3", bucket: "elsewhere")).Should().Be(ProviderRefusal.PurgePending);
        ObjectStorageProviderRules.Add(awaiting, S3("other", bucket: "elsewhere")).Should().BeNull();
    }

    [Fact]
    public void Purging_needs_a_completed_unpurged_migration_whose_source_does_not_share_the_active_location()
    {
        var ready = Context("s3", ObjectStorageMigrationStatus.Done, source: "fs", target: "s3", Fs("fs"), S3("s3"));
        var purged = ready with { LatestMigration = ready.LatestMigration! with { Purged = true } };
        var running = Context("s3", ObjectStorageMigrationStatus.Copying, source: "fs", target: "s3", Fs("fs"), S3("s3"));
        var none = Context("s3", extra: [Fs("fs"), S3("s3")]);
        var sourceIsActive = Context("fs", ObjectStorageMigrationStatus.Done, source: "fs", target: "s3", Fs("fs"), S3("s3"));
        var unknown = Context("s3", ObjectStorageMigrationStatus.Done, source: "gone", target: "s3", S3("s3"));
        var aliased = Context("s3b", ObjectStorageMigrationStatus.Done, source: "s3a", target: "s3b", S3("s3a"), S3("s3b"));
        var nested = Context("fsb", ObjectStorageMigrationStatus.Done, source: "fsa", target: "fsb", Fs("fsa", "/data/a"), Fs("fsb", "/data/a/inner"));

        ObjectStorageProviderRules.Purge(ready).Should().BeNull();
        ObjectStorageProviderRules.Purge(purged).Should().Be(ProviderRefusal.NothingToPurge);
        ObjectStorageProviderRules.Purge(running).Should().Be(ProviderRefusal.NothingToPurge);
        ObjectStorageProviderRules.Purge(none).Should().Be(ProviderRefusal.NothingToPurge);
        ObjectStorageProviderRules.Purge(sourceIsActive).Should().Be(ProviderRefusal.PurgeSourceIsActive);
        ObjectStorageProviderRules.Purge(unknown).Should().Be(ProviderRefusal.PurgeSourceUnknown);
        ObjectStorageProviderRules.Purge(aliased).Should().Be(ProviderRefusal.LocationInUse);
        ObjectStorageProviderRules.Purge(nested).Should().Be(ProviderRefusal.LocationInUse);
    }

    [Theory]
    [InlineData("fs", ObjectStorageProviderKind.Filesystem, null)]
    [InlineData("fs", ObjectStorageProviderKind.S3, ProviderRefusal.NameKindMismatch)]
    [InlineData("s3", ObjectStorageProviderKind.S3, null)]
    [InlineData("s3", ObjectStorageProviderKind.Filesystem, ProviderRefusal.NameKindMismatch)]
    [InlineData("cold", ObjectStorageProviderKind.Filesystem, null)]
    [InlineData("cold", ObjectStorageProviderKind.S3, null)]
    public void The_names_fs_and_s3_belong_to_their_kind(string name, ObjectStorageProviderKind kind, ProviderRefusal? expected)
    {
        var candidate = kind == ObjectStorageProviderKind.S3 ? S3(name) : Fs(name);

        ObjectStorageProviderRules.Add(Context(), candidate).Should().Be(expected);
    }

    [Theory]
    [InlineData(true, ProviderRefusal.MixedFleet)]
    [InlineData(false, null)]
    public void Every_provider_change_and_switch_is_refused_only_while_builds_are_mixed(bool mixed, ProviderRefusal? expected) =>
        ObjectStorageProviderRules.MixedFleet(mixed).Should().Be(expected);

    public static TheoryData<ProviderRefusal> EveryRefusal()
    {
        var data = new TheoryData<ProviderRefusal>();
        foreach (var refusal in Enum.GetValues<ProviderRefusal>()) data.Add(refusal);
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryRefusal))]
    public void Every_refusal_has_a_snake_case_code(ProviderRefusal refusal)
    {
        refusal.Code().Should().MatchRegex("^storage_[a-z_]+$");
    }

    [Fact]
    public void No_two_refusals_share_a_code()
    {
        var all = Enum.GetValues<ProviderRefusal>();

        all.Select(r => r.Code()).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(ProviderRefusal.InvalidName)]
    [InlineData(ProviderRefusal.ReservedName)]
    [InlineData(ProviderRefusal.AlreadyExists)]
    [InlineData(ProviderRefusal.NotFound)]
    [InlineData(ProviderRefusal.Active)]
    [InlineData(ProviderRefusal.InMigration)]
    [InlineData(ProviderRefusal.TargetOfRunningMigration)]
    [InlineData(ProviderRefusal.LocationOfActive)]
    [InlineData(ProviderRefusal.InvalidSettings)]
    [InlineData(ProviderRefusal.UnknownTarget)]
    [InlineData(ProviderRefusal.AlreadyActive)]
    [InlineData(ProviderRefusal.LocationInUse)]
    [InlineData(ProviderRefusal.PurgePending)]
    [InlineData(ProviderRefusal.NameKindMismatch)]
    [InlineData(ProviderRefusal.SameStorage)]
    public void A_refusal_about_one_provider_names_it(ProviderRefusal refusal)
    {
        refusal.Detail("my-provider").Should().Contain("'my-provider'");
    }

    public static TheoryData<ObjectStorageProviderDefinition, ObjectStorageProviderDefinition> UnsetVersusBlankSettings() => new()
    {
        { Fs("fs"), Fs("fs") with { Bucket = "  " } },
        { Fs("fs"), Fs("fs") with { Prefix = "  " } },
        { Fs("fs"), Fs("fs") with { Endpoint = "  " } },
        { Fs("fs") with { Bucket = "  " }, Fs("fs") },
        { S3("fs"), S3("fs") with { RootPath = "  " } },
        { S3("fs"), S3("fs") with { Prefix = "  " } },
        { S3("fs"), S3("fs") with { Endpoint = "  " } },
        { S3("fs"), S3("fs") with { Bucket = " bucket-a " } },
    };

    [Theory]
    [MemberData(nameof(UnsetVersusBlankSettings))]
    public void Writing_an_unset_location_setting_as_blank_text_does_not_move_the_active_provider(
        ObjectStorageProviderDefinition before, ObjectStorageProviderDefinition after)
    {
        var context = Context("fs", extra: before);

        ObjectStorageProviderRules.Edit(context, "fs", after).Should().BeNull();
    }

    [Fact]
    public void Writing_an_unset_location_setting_as_blank_text_does_not_move_the_unpurged_source()
    {
        var context = Context("db", ObjectStorageMigrationStatus.Done, source: "s3", target: "db", extra: S3("s3"));

        ObjectStorageProviderRules.Edit(context, "s3", S3("s3") with { RootPath = "  ", Prefix = "  " }).Should().BeNull();
    }
}
