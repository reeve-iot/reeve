using Microsoft.Extensions.Configuration;
using Reeve.Application.Abstractions;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Workloads.Managed;

public sealed record WorkloadDeclaration<TDeclared>(TDeclared? Declared, string? Problem)
    where TDeclared : class;

public sealed class DeclaredWorkloadSettingsReader(
    IConfiguration configuration,
    ManagedDirectoryState directory,
    ISecretResolver secrets,
    IKnownSecretRegistry knownSecrets,
    TimeProvider time)
{
    private const string FileSuffix = "_FILE";

    private const string ReferenceSuffix = "_REF";

    private static readonly TimeSpan SecretsBound = TimeSpan.FromSeconds(30);

    public Task<WorkloadDeclaration<DeclaredWorkloadProviders>> ProvidersAsync(CancellationToken cancellationToken) =>
        ReadAsync(
            WorkloadProvidersDescriptor.SectionName, WorkloadProvidersDescriptor.SecretFields,
            WorkloadProvidersDescriptor.Bind, WorkloadProvidersDescriptor.Validate, cancellationToken);

    public Task<WorkloadDeclaration<DeclaredWorkloadOrchestrator>> OrchestratorAsync(CancellationToken cancellationToken) =>
        ReadAsync(
            WorkloadOrchestratorDescriptor.SectionName, [],
            WorkloadOrchestratorDescriptor.Bind, (declared, _) => WorkloadOrchestratorDescriptor.Validate(declared), cancellationToken);

    private async Task<WorkloadDeclaration<TDeclared>> ReadAsync<TDeclared>(
        string sectionName,
        IReadOnlyList<string> secretFields,
        Func<IConfiguration, TDeclared?> bind,
        Func<TDeclared, IConfigurationSection, IReadOnlyList<string>> validate,
        CancellationToken cancellationToken)
        where TDeclared : class, new()
    {
        var path = ManagedSections.PathOf(sectionName);
        if (directory.Fault is { } fault) return Refused<TDeclared>([fault]);
        var snapshot = ManagedSections.Snapshot(configuration, sectionName);
        if (!snapshot.Present)
            return Refused<TDeclared>([$"The section {path} is no longer present; the stored settings stay in force and can be edited after a restart"]);

        var problems = ManagedSections.UnknownKeys(typeof(TDeclared), snapshot.Section).Select(key => $"{key} is not a setting of {path}").ToList();
        var settings = SettingsOf(snapshot.Section, secretFields, problems);
        if (problems.Count > 0) return Refused<TDeclared>(problems);

        var pairs = await ResolveAsync(sectionName, settings, problems, cancellationToken).ConfigureAwait(false);
        if (problems.Count > 0) return Refused<TDeclared>(problems);

        if (!TryBind(bind, pairs, out var declared))
        {
            var misfit = pairs.Where(pair => !TryBind(bind, [pair], out _)).Select(pair => pair.Key).FirstOrDefault();
            return Refused<TDeclared>([misfit is null ? $"{path} could not be read" : $"{misfit} has a value or shape that does not fit its setting"]);
        }

        var valid = declared ?? new TDeclared();
        problems.AddRange(validate(valid, snapshot.Section));
        return problems.Count > 0 ? Refused<TDeclared>(problems) : new WorkloadDeclaration<TDeclared>(valid, null);
    }

    private static WorkloadDeclaration<TDeclared> Refused<TDeclared>(IReadOnlyList<string> problems)
        where TDeclared : class =>
        new(null, ManagedSections.Summarise(problems));

    private static List<DeclaredSetting> SettingsOf(IConfigurationSection section, IReadOnlyList<string> secretFields, List<string> problems)
    {
        var settings = new List<DeclaredSetting>();
        foreach (var (key, value) in Leaves(section, section.Path.Length + 1))
        {
            var source = key.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase) ? SettingSource.File
                : key.EndsWith(ReferenceSuffix, StringComparison.OrdinalIgnoreCase) ? SettingSource.Reference
                : SettingSource.Inline;
            var name = source switch
            {
                SettingSource.File => key[..^FileSuffix.Length],
                SettingSource.Reference => key[..^ReferenceSuffix.Length],
                _ => key,
            };
            var secret = secretFields.Any(field => Matches(field, name));
            if (source is not SettingSource.Inline && !secret) problems.Add($"{key} is not a secret setting");
            else if (source is SettingSource.Inline || !string.IsNullOrEmpty(value)) settings.Add(new DeclaredSetting(name, value, source, secret));
        }

        problems.AddRange(settings
            .GroupBy(setting => setting.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key} has more than one source; declare it once, as the value, with {FileSuffix} or with {ReferenceSuffix}"));
        return settings;
    }

    private static IEnumerable<(string Key, string? Value)> Leaves(IConfigurationSection section, int pathOffset)
    {
        foreach (var child in section.GetChildren())
        {
            var hasChildren = false;
            foreach (var leaf in Leaves(child, pathOffset))
            {
                hasChildren = true;
                yield return leaf;
            }

            if (!hasChildren || child.Value is not null) yield return (child.Path[pathOffset..], child.Value);
        }
    }

    private static bool Matches(string field, string name)
    {
        var expected = field.Split(':');
        var actual = name.Split(':');
        return expected.Length == actual.Length
            && expected.Zip(actual).All(pair => pair.First == "*" || string.Equals(pair.First, pair.Second, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<List<KeyValuePair<string, string?>>> ResolveAsync(
        string sectionName, List<DeclaredSetting> settings, List<string> problems, CancellationToken cancellationToken)
    {
        using var bound = new CancellationTokenSource(SecretsBound, time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(bound.Token, cancellationToken);
        var pairs = new List<KeyValuePair<string, string?>>();
        foreach (var setting in settings)
        {
            var value = setting.Source switch
            {
                SettingSource.File => await ReadFileAsync(setting.Value!, bounded.Token).ConfigureAwait(false),
                SettingSource.Reference => await ReadReferenceAsync(setting.Value!, bounded.Token).ConfigureAwait(false),
                _ => setting.Value,
            };
            cancellationToken.ThrowIfCancellationRequested();
            if (setting.Source is not SettingSource.Inline && string.IsNullOrWhiteSpace(value))
            {
                problems.Add($"Cannot resolve {setting.Name} ({setting.Value})");
                continue;
            }

            if (setting.Secret) knownSecrets.Register($"managed:{sectionName}:{setting.Name}", value);
            pairs.Add(new KeyValuePair<string, string?>(setting.Name, value));
        }

        return pairs;
    }

    private static async Task<string?> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var value = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return value.EndsWith("\r\n", StringComparison.Ordinal) ? value[..^2] : value.EndsWith('\n') ? value[..^1] : value;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<string?> ReadReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return (await secrets.ResolveAsync(reference, cancellationToken).ConfigureAwait(false)).Value;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryBind<TDeclared>(Func<IConfiguration, TDeclared?> bind, IEnumerable<KeyValuePair<string, string?>> pairs, out TDeclared? declared)
        where TDeclared : class
    {
        try
        {
            declared = bind(new ConfigurationBuilder().AddInMemoryCollection(pairs).Build());
            return true;
        }
        catch (InvalidOperationException)
        {
            declared = null;
            return false;
        }
    }

    private enum SettingSource
    {
        Inline,
        File,
        Reference,
    }

    private sealed record DeclaredSetting(string Name, string? Value, SettingSource Source, bool Secret);
}
