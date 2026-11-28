using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

public sealed class ManagedObjectStorageOptions
{
    public const string SectionName = "ObjectStorage";

    public List<ManagedObjectStorageProviderOptions> Providers { get; set; } = [];
}

public sealed class ManagedObjectStorageProviderOptions
{
    public string? Name { get; set; }

    public string? Kind { get; set; }

    public string? RootPath { get; set; }

    public string? Endpoint { get; set; }

    public string? Region { get; set; }

    public string? Bucket { get; set; }

    public string? AccessKey { get; set; }

    public string? SecretKey { get; set; }

    internal string? SecretKeyRefusal { get; set; }

    public string? Prefix { get; set; }

    public bool? ForcePathStyle { get; set; }
}

public static class ManagedObjectStorage
{
    public const string DefaultRegion = "us-east-1";

    public static ManagedFeatureBinding<ManagedObjectStorageOptions, ObjectStorageConfig> Binding { get; } = new(
        ManagedObjectStorageOptions.SectionName,
        Validate,
        Build,
        services => services.GetRequiredService<ManagedObjectStorageApplier>().Apply,
        Bind);

    internal static ManagedObjectStorageOptions Bind(IConfigurationSection section, ManagedSecretBindings secrets)
    {
        var items = section.GetSection(nameof(ManagedObjectStorageOptions.Providers)).GetChildren().ToList();
        var options = new ManagedObjectStorageOptions
        {
            Providers = [.. items.Select(item => item.Get<ManagedObjectStorageProviderOptions>() ?? new ManagedObjectStorageProviderOptions())],
        };
        for (var position = 0; position < items.Count; position++)
        {
            var provider = options.Providers[position];
            var secret = secrets.Resolve(FeatureKeys.ObjectStorage, provider.Name, nameof(ManagedObjectStorageProviderOptions.SecretKey), items[position]);
            provider.SecretKey = secret.Value;
            provider.SecretKeyRefusal = secret.Refusal;
        }

        return options;
    }

    public static IReadOnlyList<string> Validate(ManagedObjectStorageOptions options)
    {
        var problems = new List<string>();
        var usable = new List<(int Index, ObjectStorageProviderDefinition Definition)>();
        for (var index = 0; index < options.Providers.Count; index++)
        {
            var before = problems.Count;
            var provider = options.Providers[index];
            ValidateProvider(options, index, provider, problems);
            if (problems.Count == before) usable.Add((index, ToDefinition(provider)));
        }

        for (var first = 0; first < usable.Count; first++)
        {
            for (var second = first + 1; second < usable.Count; second++)
            {
                if (ObjectStorageProviderLocations.Overlap(usable[first].Definition, usable[second].Definition))
                    problems.Add($"Providers:{usable[second].Index} would share storage with Providers:{usable[first].Index}");
            }
        }

        return problems;
    }

    public static ObjectStorageConfig Build(ManagedObjectStorageOptions options) =>
        ObjectStorageProviderCatalog.Compose(options.Providers.Select(ToDefinition));

    internal static IReadOnlyList<string> Refusals(
        ProviderRuleContext context, IReadOnlyDictionary<string, ProviderLocation> recorded, ObjectStorageConfig next) =>
        [.. LocationRefusals(context, recorded, next), .. PresenceRefusals(context, next)];

    internal static IReadOnlyList<string> LocationRefusals(
        ProviderRuleContext context, IReadOnlyDictionary<string, ProviderLocation> recorded, ObjectStorageConfig next)
    {
        var locked = ProviderLocationLedger.Locked(context);
        var held = locked
            .Where(recorded.ContainsKey)
            .Select(name => recorded[name].ToDefinition(name))
            .OfType<ObjectStorageProviderDefinition>()
            .ToDictionary(definition => definition.Name, StringComparer.Ordinal);
        var rules = context with
        {
            Providers = [.. context.Providers.Where(p => !held.ContainsKey(p.Name)), .. held.Values],
        };
        var problems = new List<string>();
        foreach (var existing in rules.Providers.Where(p => p.Kind != ObjectStorageProviderKind.Database))
        {
            var updated = next.Find(existing.Name);
            var refusal = updated is null || existing.Kind != updated.Kind && !locked.Contains(existing.Name)
                ? ObjectStorageProviderRules.Remove(rules, existing.Name)
                : Moved(context.Find(existing.Name), held.GetValueOrDefault(existing.Name), updated)
                    ? ObjectStorageProviderRules.Edit(rules, existing.Name, updated)
                    : null;
            if (refusal is { } reason and not ProviderRefusal.LocationInUse)
                problems.Add($"{reason.Code()}: {reason.Detail(existing.Name)}");
        }

        return problems;
    }

    internal static IReadOnlyList<string> PresenceRefusals(ProviderRuleContext context, ObjectStorageConfig next)
    {
        var problems = new List<string>();
        if (next.Find(context.ActiveProvider) is null && context.Find(context.ActiveProvider) is null)
            problems.Add($"the list does not contain the active provider '{context.ActiveProvider}'");
        if (context.RunningMigration is { } running && next.Find(running.Target) is null && context.Find(running.Target) is null)
            problems.Add($"the list does not contain '{running.Target}', the target of a running migration");
        if (context.AwaitingPurge is { } done && next.Find(done.Source) is null && context.Find(done.Source) is null)
            problems.Add($"the list does not contain '{done.Source}', the source of a completed migration that has not been purged");
        return problems;
    }

    private static bool Moved(
        ObjectStorageProviderDefinition? installed, ObjectStorageProviderDefinition? recorded, ObjectStorageProviderDefinition updated) =>
        installed is not null && installed != updated
        || recorded is not null && ProviderLocation.Of(recorded) != ProviderLocation.Of(updated);

    private static void ValidateProvider(
        ManagedObjectStorageOptions options, int index, ManagedObjectStorageProviderOptions provider, List<string> problems)
    {
        var path = $"Providers:{index}";
        var name = provider.Name?.Trim();
        if (string.Equals(name, ObjectStorageProviderNames.Database, StringComparison.Ordinal))
            problems.Add($"{path}:Name is the reserved name of the built-in database provider");
        else if (!ObjectStorageProviderNames.IsValid(name))
            problems.Add($"{path}:Name must be lowercase letters, digits and hyphens, starting with a letter or digit, up to 63 characters");
        else if (options.Providers.Take(index).Any(other => string.Equals(other.Name?.Trim(), name, StringComparison.Ordinal)))
            problems.Add($"{path}:Name repeats the name of an earlier provider");

        if (!Enum.TryParse<ObjectStorageProviderKind>(provider.Kind?.Trim(), ignoreCase: true, out var kind)
            || kind is not (ObjectStorageProviderKind.Filesystem or ObjectStorageProviderKind.S3))
        {
            problems.Add($"{path}:Kind must be Filesystem or S3");
            return;
        }

        if (name == ObjectStorageProviderNames.Filesystem && kind != ObjectStorageProviderKind.Filesystem
            || name == ObjectStorageProviderNames.S3 && kind != ObjectStorageProviderKind.S3)
        {
            problems.Add($"{path}:Name 'fs' is a Filesystem provider and 's3' an S3 provider");
        }

        if (kind == ObjectStorageProviderKind.Filesystem) ValidateFilesystem(path, provider, problems);
        else ValidateS3(path, provider, problems);
    }

    private static void ValidateFilesystem(string path, ManagedObjectStorageProviderOptions provider, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(provider.RootPath) || !Path.IsPathRooted(provider.RootPath.Trim()))
            problems.Add($"{path}:RootPath must be an absolute path");
        if (provider.SecretKeyRefusal is { } refusal) problems.Add(refusal);
        foreach (var (key, set) in new[]
        {
            (nameof(provider.Endpoint), provider.Endpoint is not null), (nameof(provider.Region), provider.Region is not null),
            (nameof(provider.Bucket), provider.Bucket is not null), (nameof(provider.AccessKey), provider.AccessKey is not null),
            (nameof(provider.SecretKey), provider.SecretKey is not null), (nameof(provider.Prefix), provider.Prefix is not null),
            (nameof(provider.ForcePathStyle), provider.ForcePathStyle is not null),
        })
        {
            if (set) problems.Add($"{path}:{key} does not apply to a Filesystem provider");
        }
    }

    private static void ValidateS3(string path, ManagedObjectStorageProviderOptions provider, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(provider.Bucket)) problems.Add($"{path}:Bucket is required");
        if (string.IsNullOrWhiteSpace(provider.AccessKey)) problems.Add($"{path}:AccessKey is required");
        if (provider.SecretKeyRefusal is { } refusal) problems.Add(refusal);
        else if (string.IsNullOrWhiteSpace(provider.SecretKey))
            problems.Add($"{path}:SecretKey is required (SecretKey_FILE and SecretKey_REF are read at start only)");
        if (provider.RootPath is not null) problems.Add($"{path}:RootPath does not apply to an S3 provider");
    }

    private static ObjectStorageProviderDefinition ToDefinition(ManagedObjectStorageProviderOptions provider)
    {
        var kind = Enum.Parse<ObjectStorageProviderKind>(provider.Kind!.Trim(), ignoreCase: true);
        var definition = new ObjectStorageProviderDefinition
        {
            Name = provider.Name!.Trim(),
            Kind = kind,
            Origin = ObjectStorageProviderOrigin.Managed,
        };
        return kind == ObjectStorageProviderKind.Filesystem
            ? definition with { RootPath = provider.RootPath?.Trim() }
            : definition with
            {
                Endpoint = NullIfBlank(provider.Endpoint),
                Region = NullIfBlank(provider.Region) ?? DefaultRegion,
                Bucket = provider.Bucket?.Trim(),
                AccessKey = provider.AccessKey?.Trim(),
                SecretKey = provider.SecretKey,
                Prefix = NullIfBlank(provider.Prefix),
                ForcePathStyle = provider.ForcePathStyle ?? false,
            };
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class ManagedObjectStorageApplier(ObjectStorageProviderCatalog catalog, IServiceScopeFactory scopes, TimeProvider time)
{
    internal static readonly TimeSpan ReloadTimeout = TimeSpan.FromSeconds(10);

    private readonly object installLock = new();
    private volatile bool databaseReadable;

    internal void Apply(ObjectStorageConfig config)
    {
        lock (installLock)
        {
            if (!databaseReadable)
            {
                catalog.Install(config);
                return;
            }
        }

        using var timeout = new CancellationTokenSource(ReloadTimeout);
        try
        {
            ApplyAsync(config, timeout.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new ManagedChangeDeferredException("the database did not answer in time");
        }
    }

    public async Task EnforceAtBootAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var checkedConfig = catalog.Current;
            await CheckAtBootAsync(checkedConfig, cancellationToken).ConfigureAwait(false);
            lock (installLock)
            {
                if (ReferenceEquals(catalog.Current, checkedConfig))
                {
                    databaseReadable = true;
                    return;
                }
            }
        }
    }

    private async Task CheckAtBootAsync(ObjectStorageConfig config, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var mayRecord = await ObjectStorageAuthority.TryTakeMigrationMutexAsync(db, cancellationToken).ConfigureAwait(false);
        var refusals = await ProviderLocationLedger.CheckAsync(
            db, [ObjectStorageProviderDefinition.BuiltInDatabase], config, checkPresence: true, mayRecord, time.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);
        if (refusals.Count > 0)
            throw new ManagedConfigurationException(FeatureKeys.ObjectStorage, ManagedObjectStorageOptions.SectionName, refusals);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyAsync(ObjectStorageConfig config, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await ObjectStorageAuthority.TryTakeMigrationMutexAsync(db, cancellationToken).ConfigureAwait(false))
            throw new ManagedChangeDeferredException("another storage change is starting or a purge is running");
        var refusals = await ProviderLocationLedger.CheckAsync(
            db, catalog.Current.Providers, config, checkPresence: true, mayRecord: true, time.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);
        if (refusals.Count > 0) throw new ManagedChangeRefusedException(ManagedSections.Summarise(refusals));
        catalog.Install(config);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
