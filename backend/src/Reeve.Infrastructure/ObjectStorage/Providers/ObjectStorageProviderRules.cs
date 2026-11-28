using Reeve.Infrastructure.ObjectStorage.Migration;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

public enum ProviderRefusal
{
    InvalidName,
    ReservedName,
    AlreadyExists,
    NotFound,
    BuiltIn,
    Active,
    InMigration,
    TargetOfRunningMigration,
    LocationOfActive,
    InvalidSettings,
    UnknownTarget,
    AlreadyActive,
    MigrationRunning,
    LocationInUse,
    PurgePending,
    NameKindMismatch,
    NothingToPurge,
    PurgeSourceIsActive,
    PurgeSourceUnknown,
    MixedFleet,
    SameStorage,
    NothingToAbort,
}

internal sealed record ProviderMigration(string Source, string Target, string Status, bool Purged = false)
{
    public bool IsRunning => ObjectStorageMigrationStatus.IsNonTerminal(Status);

    public bool IsAwaitingPurge =>
        Status == ObjectStorageMigrationStatus.Done && !Purged && !string.Equals(Source, Target, StringComparison.Ordinal);
}

internal sealed record ProviderRuleContext(
    IReadOnlyList<ObjectStorageProviderDefinition> Providers,
    string ActiveProvider,
    ProviderMigration? LatestMigration)
{
    public ObjectStorageProviderDefinition? Find(string name) =>
        Providers.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));

    public ProviderMigration? RunningMigration => LatestMigration is { IsRunning: true } running ? running : null;

    public ProviderMigration? AwaitingPurge => LatestMigration is { IsAwaitingPurge: true } done ? done : null;

    public ObjectStorageProviderDefinition? ActiveDefinition => Find(ActiveProvider);

    public bool IsAwaitingPurgeSource(string name) =>
        AwaitingPurge is { } done && string.Equals(done.Source, name, StringComparison.Ordinal);

    public ObjectStorageProviderDefinition? ProviderSharingLocationWith(ObjectStorageProviderDefinition candidate) =>
        Providers.FirstOrDefault(p =>
            !string.Equals(p.Name, candidate.Name, StringComparison.Ordinal) && ObjectStorageProviderLocations.Overlap(p, candidate));
}

internal static class ObjectStorageProviderRules
{
    public static ProviderRefusal? Add(ProviderRuleContext context, ObjectStorageProviderDefinition provider)
    {
        if (string.Equals(provider.Name, ObjectStorageProviderNames.Database, StringComparison.Ordinal))
        {
            return ProviderRefusal.ReservedName;
        }

        if (!ObjectStorageProviderNames.IsValid(provider.Name))
        {
            return ProviderRefusal.InvalidName;
        }

        if (context.Find(provider.Name) is not null)
        {
            return ProviderRefusal.AlreadyExists;
        }

        if (context.IsAwaitingPurgeSource(provider.Name))
        {
            return ProviderRefusal.PurgePending;
        }

        if (!NameMatchesKind(provider))
        {
            return ProviderRefusal.NameKindMismatch;
        }

        if (!HasRequiredSettings(provider))
        {
            return ProviderRefusal.InvalidSettings;
        }

        return context.ProviderSharingLocationWith(provider) is null ? null : ProviderRefusal.LocationInUse;
    }

    public static ProviderRefusal? Edit(ProviderRuleContext context, string name, ObjectStorageProviderDefinition updated)
    {
        var existing = context.Find(name);
        if (existing is null)
        {
            return ProviderRefusal.NotFound;
        }

        if (existing.Kind == ObjectStorageProviderKind.Database)
        {
            return ProviderRefusal.BuiltIn;
        }

        if (context.RunningMigration is { } running && string.Equals(running.Target, name, StringComparison.Ordinal))
        {
            return ProviderRefusal.TargetOfRunningMigration;
        }

        if (updated.Kind != existing.Kind || !HasRequiredSettings(updated))
        {
            return ProviderRefusal.InvalidSettings;
        }

        if (context.IsAwaitingPurgeSource(name) && LocationOf(existing) != LocationOf(updated))
        {
            return ProviderRefusal.PurgePending;
        }

        if (string.Equals(context.ActiveProvider, name, StringComparison.Ordinal) && LocationOf(existing) != LocationOf(updated))
        {
            return ProviderRefusal.LocationOfActive;
        }

        return context.ProviderSharingLocationWith(updated with { Name = name }) is null ? null : ProviderRefusal.LocationInUse;
    }

    public static ProviderRefusal? Remove(ProviderRuleContext context, string name)
    {
        var existing = context.Find(name);
        if (existing is null)
        {
            return ProviderRefusal.NotFound;
        }

        if (existing.Kind == ObjectStorageProviderKind.Database)
        {
            return ProviderRefusal.BuiltIn;
        }

        if (string.Equals(context.ActiveProvider, name, StringComparison.Ordinal))
        {
            return ProviderRefusal.Active;
        }

        if (context.RunningMigration is { } running && string.Equals(running.Target, name, StringComparison.Ordinal))
        {
            return ProviderRefusal.InMigration;
        }

        if (context.IsAwaitingPurgeSource(name))
        {
            return ProviderRefusal.PurgePending;
        }

        return null;
    }

    public static ProviderRefusal? Switch(ProviderRuleContext context, string target)
    {
        if (context.Find(target) is not { } definition)
        {
            return ProviderRefusal.UnknownTarget;
        }

        if (string.Equals(context.ActiveProvider, target, StringComparison.Ordinal))
        {
            return ProviderRefusal.AlreadyActive;
        }

        if (context.RunningMigration is not null)
        {
            return ProviderRefusal.MigrationRunning;
        }

        return context.ActiveDefinition is { } active && ObjectStorageProviderLocations.Overlap(active, definition)
            ? ProviderRefusal.LocationInUse
            : null;
    }

    public static ProviderRefusal? Purge(ProviderRuleContext context)
    {
        if (context.AwaitingPurge is not { } done)
        {
            return ProviderRefusal.NothingToPurge;
        }

        if (string.Equals(done.Source, context.ActiveProvider, StringComparison.Ordinal))
        {
            return ProviderRefusal.PurgeSourceIsActive;
        }

        if (context.Find(done.Source) is not { } source)
        {
            return ProviderRefusal.PurgeSourceUnknown;
        }

        return context.ActiveDefinition is { } active && ObjectStorageProviderLocations.Overlap(active, source)
            ? ProviderRefusal.LocationInUse
            : null;
    }

    public static ProviderRefusal? MixedFleet(bool fleetHasSeveralBuilds) =>
        fleetHasSeveralBuilds ? ProviderRefusal.MixedFleet : null;

    public static string Code(this ProviderRefusal refusal) => refusal switch
    {
        ProviderRefusal.InvalidName => "storage_provider_name_invalid",
        ProviderRefusal.ReservedName => "storage_provider_name_reserved",
        ProviderRefusal.AlreadyExists => "storage_provider_exists",
        ProviderRefusal.NotFound => "storage_provider_not_found",
        ProviderRefusal.BuiltIn => "storage_provider_built_in",
        ProviderRefusal.Active => "storage_provider_active",
        ProviderRefusal.InMigration => "storage_provider_in_migration",
        ProviderRefusal.TargetOfRunningMigration => "storage_provider_migration_target",
        ProviderRefusal.LocationOfActive => "storage_provider_location_locked",
        ProviderRefusal.InvalidSettings => "storage_provider_settings_invalid",
        ProviderRefusal.UnknownTarget => "storage_switch_unknown_provider",
        ProviderRefusal.AlreadyActive => "storage_switch_already_active",
        ProviderRefusal.MigrationRunning => "storage_switch_migration_running",
        ProviderRefusal.LocationInUse => "storage_provider_location_in_use",
        ProviderRefusal.PurgePending => "storage_provider_purge_pending",
        ProviderRefusal.NameKindMismatch => "storage_provider_name_kind_mismatch",
        ProviderRefusal.NothingToPurge => "storage_purge_nothing_to_purge",
        ProviderRefusal.PurgeSourceIsActive => "storage_purge_source_active",
        ProviderRefusal.PurgeSourceUnknown => "storage_purge_source_unknown",
        ProviderRefusal.MixedFleet => "storage_mixed_fleet",
        ProviderRefusal.SameStorage => "storage_provider_same_storage",
        ProviderRefusal.NothingToAbort => "storage_abort_nothing_running",
        _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
    };

    public static string Detail(this ProviderRefusal refusal, string name) => refusal switch
    {
        ProviderRefusal.InvalidName => $"'{name}' is not a valid provider name: use lowercase letters, digits and hyphens, starting with a letter or digit, up to 63 characters.",
        ProviderRefusal.ReservedName => $"'{name}' is the built-in database provider and its name is reserved.",
        ProviderRefusal.AlreadyExists => $"A provider named '{name}' already exists. Edit it instead.",
        ProviderRefusal.NotFound => $"No provider named '{name}' exists.",
        ProviderRefusal.BuiltIn => "The built-in database provider cannot be edited or removed.",
        ProviderRefusal.Active => $"'{name}' is the active provider. Switch to another provider first.",
        ProviderRefusal.InMigration => $"'{name}' is the target of a migration that has not finished.",
        ProviderRefusal.TargetOfRunningMigration => $"'{name}' is the target of a running migration and cannot be edited until it finishes.",
        ProviderRefusal.LocationOfActive => $"'{name}' is the active provider: its bucket, endpoint, prefix, path style and root path cannot change. Credentials and region can.",
        ProviderRefusal.InvalidSettings => $"The settings of '{name}' are incomplete or do not match the provider's kind.",
        ProviderRefusal.UnknownTarget => $"No provider named '{name}' exists.",
        ProviderRefusal.AlreadyActive => $"'{name}' is already the active provider.",
        ProviderRefusal.MigrationRunning => "A migration is already in progress. Wait for it to complete or fail before starting another.",
        ProviderRefusal.LocationInUse => $"'{name}' would share storage with another provider: the same bucket and endpoint with overlapping prefixes, or the same or a nested root path. Two providers must not reach the same objects.",
        ProviderRefusal.PurgePending => $"'{name}' is the source of a completed migration that has not been purged: it cannot be added again, removed or moved until it is purged. Its credentials and region can change.",
        ProviderRefusal.NameKindMismatch => $"'{name}' is reserved for the provider kind it had before: 'fs' is a filesystem provider and 's3' an S3 provider.",
        ProviderRefusal.NothingToPurge => "There is no completed migration whose source still needs purging.",
        ProviderRefusal.PurgeSourceIsActive => "The completed migration names the active provider as its source; refusing to purge active storage.",
        ProviderRefusal.PurgeSourceUnknown => "The source provider of the completed migration has no definition on this replica; cannot purge.",
        ProviderRefusal.MixedFleet => "Replicas of different builds are running. Finish the rolling update before adding, editing or removing a provider, switching or aborting a migration.",
        ProviderRefusal.SameStorage => $"A probe object written through one provider was readable through '{name}': the two reach the same storage, under a different spelling of the endpoint, an IP address and a DNS name, a symlink or a bind mount. Nothing was copied or deleted.",
        ProviderRefusal.NothingToAbort => "No migration is running: the latest one has already completed or failed.",
        _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
    };

    private static bool NameMatchesKind(ObjectStorageProviderDefinition provider) => provider.Name switch
    {
        ObjectStorageProviderNames.Filesystem => provider.Kind == ObjectStorageProviderKind.Filesystem,
        ObjectStorageProviderNames.S3 => provider.Kind == ObjectStorageProviderKind.S3,
        _ => true,
    };

    private static bool HasRequiredSettings(ObjectStorageProviderDefinition provider) => provider.Kind switch
    {
        ObjectStorageProviderKind.Filesystem => !string.IsNullOrWhiteSpace(provider.RootPath),
        ObjectStorageProviderKind.S3 => !string.IsNullOrWhiteSpace(provider.Bucket)
            && !string.IsNullOrWhiteSpace(provider.AccessKey)
            && !string.IsNullOrWhiteSpace(provider.SecretKey),
        _ => false,
    };

    private static (string RootPath, string Endpoint, string Bucket, string Prefix, bool ForcePathStyle) LocationOf(ObjectStorageProviderDefinition provider) => (
        (provider.RootPath ?? string.Empty).Trim(),
        (provider.Endpoint ?? string.Empty).Trim(),
        (provider.Bucket ?? string.Empty).Trim(),
        (provider.Prefix ?? string.Empty).Trim(),
        provider.ForcePathStyle);
}
