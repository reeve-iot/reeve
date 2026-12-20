using Microsoft.Extensions.Configuration;
using Npgsql;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Application.Secrets;

namespace Reeve.Api.Configuration;

internal static class SecretFileConfiguration
{
    private const string FileSuffix = "_FILE";

    private static readonly string[] Suffixes = ["", FileSuffix, "_REF"];
    internal static readonly TimeSpan SecretFilePoll = TimeSpan.FromMilliseconds(200);

    internal static (string Form, string Value)? Select(string key, IReadOnlyCollection<(string Form, string Value, int Layer)> found)
    {
        var forms = found.GroupBy(item => item.Form, StringComparer.Ordinal).ToArray();
        if (forms.Length > 1)
            throw new InvalidOperationException($"Secret setting '{key}' has multiple sources: {string.Join(", ", forms.Select(group => group.Key))}.");
        if (forms.Length == 0) return null;
        var winner = found.Select((item, order) => (item, order)).MaxBy(pair => (pair.item.Layer, pair.order)).item;
        return (winner.Form, winner.Value);
    }

    public static ManagedSecretBindings AddSecretFiles(this ConfigurationManager configuration)
        => configuration.AddSecretFiles(TimeProvider.System);

    internal static ManagedSecretBindings AddSecretFiles(this ConfigurationManager configuration, TimeProvider time)
        => AddSecretFiles(configuration,
            (config, references) => Reeve.Infrastructure.DependencyInjection.ServiceCollectionExtensions.ResolveStartupSecretReferencesAsync(config, references),
            message => Console.Error.WriteLine($"Warning: {message}"),
            time);

    internal static ManagedSecretBindings AddSecretFiles(this ConfigurationManager configuration,
        Func<IConfiguration, IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> resolveReferences,
        Action<string>? logWarning = null,
        TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        var bindings = new ManagedSecretBindings();
        var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(item => item.Key is string)
            .Select(item => ((string)item.Key, Convert.ToString(item.Value) ?? ""))
            .ToArray();
        var providers = ((IConfigurationRoot)configuration).Providers.ToArray();
        var environmentLayer = Array.FindLastIndex(providers, provider => provider.GetType().Name.Contains("EnvironmentVariables", StringComparison.Ordinal));
        var selected = new Dictionary<string, (string Form, string Value)>(StringComparer.OrdinalIgnoreCase);
        var liveFromDirectory = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var managedLayers = providers.Select((provider, index) => (provider, index))
            .Where(item => item.provider is ISecretFormConfigurationProvider).Select(item => item.index).ToHashSet();
        WarnForUnknownSecretForms(environment, logWarning);
        SelectSecretForms(configuration, providers, environment, environmentLayer, managedLayers, selected, liveFromDirectory);

        var timeout = int.TryParse(Environment.GetEnvironmentVariable("REEVE_SECRET_FILE_TIMEOUT_SECONDS"), out var parsed)
            ? TimeSpan.FromSeconds(Math.Clamp(parsed, 1, 3600)) : TimeSpan.FromMinutes(2);
        var until = time.GetUtcNow() + timeout;
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        data["DataProtection:SecretSettingsResolved"] = "true";
        var references = selected
            .Where(pair => pair.Value.Form.EndsWith("_REF", StringComparison.OrdinalIgnoreCase) && !IsDataProtectionKek(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, (form, value)) in selected)
            ApplySelectedSecret(configuration, bindings, data, liveFromDirectory, key, form, value, time, until, timeout);

        var resolvedReferences = resolveReferences(configuration, references);
        foreach (var (key, value) in resolvedReferences)
        {
            if (SecretSettingNames.FindListPattern(key) is { } referencePattern)
                Record(configuration, bindings, referencePattern, key, ManagedSecretForm.Reference, references.GetValueOrDefault(key, string.Empty), value);
            else data[key] = value;
        }

        ApplyPasswords(configuration, data, selected);

        if (selected.Count > 0) configuration.Sources.Add(new ReloadingFileSource(selected
            .Where(pair => pair.Value.Form.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase) && !IsListKey(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.OrdinalIgnoreCase), data, time));
        else if (data.Count > 0) configuration.AddInMemoryCollection(data);
        return bindings;
    }

    private static void SelectSecretForms(ConfigurationManager configuration, IConfigurationProvider[] providers,
        (string, string)[] environment, int environmentLayer, HashSet<int> managedLayers,
        Dictionary<string, (string Form, string Value)> selected, HashSet<string> liveFromDirectory)
    {
        foreach (var key in SecretSettingNames.All.Concat(ListSecretKeys(configuration)))
        {
            var envKey = key.Replace(":", "__", StringComparison.Ordinal);
            var found = new List<(string Form, string Value, int Layer)>();
            foreach (var suffix in Suffixes)
                AddEnvironmentForm(environment, found, envKey + suffix, key + suffix, environmentLayer);
            AddProviderForms(configuration, providers, found, key, envKey);
            if (Select(key, found) is not { } choice) continue;
            selected[key] = choice;
            if (IsPlain(choice.Form) && managedLayers.Contains(found.MaxBy(item => item.Layer).Layer)) liveFromDirectory.Add(key);
        }
    }

    private static void ApplySelectedSecret(ConfigurationManager configuration, ManagedSecretBindings bindings,
        Dictionary<string, string?> data, HashSet<string> liveFromDirectory, string key, string form, string value,
        TimeProvider time, DateTimeOffset until, TimeSpan timeout)
    {
        if (form.EndsWith("_REF", StringComparison.OrdinalIgnoreCase))
        {
            if (IsDataProtectionKek(key))
            {
                data[key] = value;
                data[key + "Source"] = "reference";
            }
            return;
        }
        if (!form.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException($"Secret setting '{key}' is empty.");
            if (IsDataProtectionKek(key)) data[key + "Source"] = "value";
            if (!liveFromDirectory.Contains(key) && !IsListKey(key)) data[key] = value;
            return;
        }

        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException($"Secret file path for '{key}' is empty.");
        var contents = WaitForSecretFile(value, time, until);
        if (string.IsNullOrWhiteSpace(contents))
            throw new InvalidOperationException($"Secret file for '{key}' was empty or did not become readable within {timeout.TotalSeconds:0} seconds.");
        if (SecretSettingNames.FindListPattern(key) is { } filePattern)
        {
            Record(configuration, bindings, filePattern, key, ManagedSecretForm.File, value, contents);
            return;
        }

        data[key] = contents;
        if (IsDataProtectionKek(key)) data[key + "Source"] = "file";
    }

    private static string? WaitForSecretFile(string value, TimeProvider time, DateTimeOffset until)
    {
        string? contents = null;
        while (time.GetUtcNow() < until)
        {
            if (File.Exists(value))
            {
                try { contents = Read(value); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (!string.IsNullOrWhiteSpace(contents)) break;
            }
            Task.Delay(SecretFilePoll, time).GetAwaiter().GetResult();
        }
        return contents;
    }

    private const string ClusterConnectionKey = "ConnectionStrings:ClusterStore";

    private static void ApplyPasswords(ConfigurationManager configuration, Dictionary<string, string?> data,
        Dictionary<string, (string Form, string Value)> selected)
    {
        string? Password(string key) => data.TryGetValue(key, out var resolved) ? resolved
            : selected.TryGetValue(key, out var choice) && IsPlain(choice.Form) ? choice.Value : null;

        if (Password("Database:Password") is { } databasePassword)
        {
            foreach (var key in new[] { "ConnectionStrings:PrimaryDatabase", "ConnectionStrings:ReplicaDatabase" })
            {
                if (string.IsNullOrEmpty(configuration[key])) continue;
                data[key] = new NpgsqlConnectionStringBuilder(configuration[key]) { Password = databasePassword }.ConnectionString;
            }
        }
        if (Password("ClusterStore:Password") is { } clusterPassword && !string.IsNullOrEmpty(configuration[ClusterConnectionKey]))
        {
            data[ClusterConnectionKey] = new NpgsqlConnectionStringBuilder(configuration[ClusterConnectionKey]) { Password = clusterPassword }.ConnectionString;
        }
        if (Password("Redis:Password") is { } redisPassword && !string.IsNullOrEmpty(configuration["Redis:ConnectionString"]))
        {
            var options = ReeveRedisConfiguration.Parse(configuration["Redis:ConnectionString"]!);
            options.Password = redisPassword;
            data["Redis:ConnectionString"] = options.ToString();
        }
    }

    private static bool IsListKey(string key) => SecretSettingNames.MatchesListPattern(key);

    private static void Record(IConfiguration configuration, ManagedSecretBindings bindings, ListSecretPattern pattern,
        string key, ManagedSecretForm form, string source, string value) =>
        bindings.Add(pattern.Feature, configuration[pattern.IdentityPath(key)], pattern.Field, form, source, value);

    private static HashSet<string> ListSecretKeys(ConfigurationManager configuration)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, _) in configuration.AsEnumerable())
        {
            var stem = name;
            foreach (var suffix in Suffixes.Where(suffix => suffix.Length > 0))
            {
                if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    stem = stem[..^suffix.Length];
                    break;
                }
            }

            if (SecretSettingNames.MatchesListPattern(stem)) keys.Add(stem);
        }

        return keys;
    }

    internal static void WarnForUnknownSecretForms((string Name, string Value)[] environment, Action<string>? logWarning)
    {
        foreach (var (name, _) in environment)
        {
            if (name.StartsWith("SecretProviders__", StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = name.EndsWith("_REF", StringComparison.OrdinalIgnoreCase) ? "_REF"
                : name.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase) ? FileSuffix : null;
            if (suffix is null) continue;
            var stem = name[..^suffix.Length];
            if (stem.EndsWith('_')) continue;
            var setting = stem.Replace("__", ":", StringComparison.Ordinal);
            if (!SecretSettingNames.IsKnown(setting))
                logWarning?.Invoke($"Environment variable '{name}' uses an unsupported secret source suffix; its setting is not a recognized secret.");
        }
    }

    private static bool IsPlain(string form) =>
        !form.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase) && !form.EndsWith("_REF", StringComparison.OrdinalIgnoreCase);

    private static bool IsSet(string form, string? value) =>
        value is not null && (form.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(value));

    private static bool IsDataProtectionKek(string key) =>
        key.Equals("DataProtection:Kek", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("DataProtection:KekPrevious", StringComparison.OrdinalIgnoreCase);

    private static void AddEnvironmentForm((string Name, string Value)[] env, List<(string Form, string Value, int Layer)> found, string name, string form, int layer)
    {
        var set = env.Where(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase) && IsSet(form, item.Value)).ToArray();
        if (set.Length > 1)
            throw new InvalidOperationException($"Secret source '{form}' is configured more than once with different casing.");
        if (set.Length == 1) found.Add((form, set[0].Value, layer));
    }

    private static void AddProviderForms(ConfigurationManager configuration, IConfigurationProvider[] providers, List<(string Form, string Value, int Layer)> found, string key, string envKey)
    {
        for (var index = 0; index < providers.Length; index++)
        {
            var provider = providers[index];
            var providerName = provider.GetType().Name;
            var userSecrets = IsUserSecretsSource(configuration.Sources.ElementAtOrDefault(index));
            var jsonReference = providerName.Contains("Json", StringComparison.Ordinal);
            var managedDirectory = provider is ISecretFormConfigurationProvider;
            if (!providerName.Contains("CommandLine", StringComparison.Ordinal) &&
                !providerName.Contains("KeyPerFile", StringComparison.Ordinal) && !userSecrets && !jsonReference && !managedDirectory) continue;
            AddFormsFromProvider(provider, providerName, userSecrets, index, found, key, envKey);
        }
    }

    private static bool IsUserSecretsSource(IConfigurationSource? source)
    {
        var path = source?.GetType().GetProperty("Path")?.GetValue(source) as string;
        return source?.GetType().Name == "JsonConfigurationSource" &&
            path?.Contains("secrets.json", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static void AddFormsFromProvider(IConfigurationProvider provider, string providerName, bool userSecrets, int index,
        List<(string Form, string Value, int Layer)> found, string key, string envKey)
    {
        foreach (var suffix in Suffixes)
        {
            if (providerName.Contains("Json", StringComparison.Ordinal) && !userSecrets && suffix != "_REF") continue;
            if (provider.TryGet(key + suffix, out var value) && IsSet(key + suffix, value)) found.Add((key + suffix, value!, index));
            else if (provider.TryGet(envKey + suffix, out value) && IsSet(key + suffix, value)) found.Add((key + suffix, value!, index));
        }
    }

    private static string Read(string path)
    {
        var value = File.ReadAllText(path);
        if (value.EndsWith("\r\n", StringComparison.Ordinal)) value = value[..^2];
        else if (value.EndsWith('\n')) value = value[..^1];
        return value;
    }

    private sealed class ReloadingFileSource(Dictionary<string, string> paths, Dictionary<string, string?> initial, TimeProvider time) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new ReloadingFileProvider(paths, initial, time);
    }

    private sealed class ReloadingFileProvider : ConfigurationProvider, IDisposable
    {
        private readonly Lock gate = new();
        private readonly Dictionary<string, string> paths;
        private readonly Dictionary<string, string?> values;
        private readonly ITimer timer;
        private int refreshing;

        public ReloadingFileProvider(Dictionary<string, string> paths, Dictionary<string, string?> initial, TimeProvider time)
        {
            this.paths = paths;
            values = new(initial, StringComparer.OrdinalIgnoreCase);
            timer = time.CreateTimer(_ => Refresh(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public override void Load()
        {
            lock (gate) Data = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
            timer.Change(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        public void Dispose() => timer.Dispose();

        private void Refresh()
        {
            if (Interlocked.Exchange(ref refreshing, 1) != 0) return;
            try
            {
                foreach (var (key, path) in paths)
                {
                    try
                    {
                        if (!File.Exists(path)) continue;
                        var next = Read(path);
                        if (string.IsNullOrWhiteSpace(next)) continue;
                        lock (gate)
                        {
                            if (values.TryGetValue(key, out var old) && old == next) continue;
                            values[key] = next;
                            Data = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
                        }
                        OnReload();
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            finally { Volatile.Write(ref refreshing, 0); }
        }
    }
}
