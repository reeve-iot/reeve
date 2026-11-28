using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Repositories;

public sealed class ManagedIndexesOptions
{
    public const string SectionName = "Indexes";

    public List<ManagedIndexOptions> Indexes { get; set; } = [];
}

public sealed class ManagedIndexOptions
{
    public string? Key { get; set; }

    public string? Name { get; set; }

    public string? Url { get; set; }

    public string? Branch { get; set; }

    public int? Priority { get; set; }

    public bool? Enabled { get; set; }

    public string? Token { get; set; }

    internal string? TokenRefusal { get; set; }
}

public sealed class ManagedIndexesSignal
{
    private readonly object gate = new();
    private TaskCompletionSource next = NewSource();

    public Task Next
    {
        get
        {
            lock (gate) return next.Task;
        }
    }

    public void Raise()
    {
        TaskCompletionSource released;
        lock (gate)
        {
            released = next;
            next = NewSource();
        }

        released.TrySetResult();
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public static partial class ManagedIndexes
{
    public const int MaxKeyLength = 64;

    public const int MaxNameLength = 200;

    public const int MaxUrlLength = 1000;

    public const int MaxBranchLength = 200;

    public const string DefaultBranch = "main";

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex Slug();

    public static ManagedFeatureBinding<ManagedIndexesOptions, IndexesConfig> CreateBinding(IConfiguration configuration)
    {
        var hostPolicy = new RepositoryHostPolicy(Options.Create(
            configuration.GetSection(RepositoryHostPolicyOptions.SectionName).Get<RepositoryHostPolicyOptions>() ?? new RepositoryHostPolicyOptions()));
        return new ManagedFeatureBinding<ManagedIndexesOptions, IndexesConfig>(
            ManagedIndexesOptions.SectionName,
            options => Validate(options, hostPolicy),
            Build,
            services =>
            {
                var secrets = services.GetRequiredService<IKnownSecretRegistry>();
                var signal = services.GetRequiredService<ManagedIndexesSignal>();
                return config =>
                {
                    foreach (var index in config.Indexes.Where(index => index.Token is not null))
                        secrets.Register($"managed-index:{index.Key}", index.Token!.Value);
                    signal.Raise();
                };
            },
            Bind);
    }

    public static IReadOnlyList<string> Validate(ManagedIndexesOptions options, RepositoryHostPolicy hostPolicy)
    {
        var problems = new List<string>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var position = 0; position < options.Indexes.Count; position++)
        {
            var index = options.Indexes[position];
            var at = $"Indexes:{position}";
            var key = (index.Key ?? string.Empty).Trim();
            if (key.Length == 0 || key.Length > MaxKeyLength || !Slug().IsMatch(ManagedIndexIdentity.Normalise(key)))
                problems.Add($"{at}:Key must be a slug of lowercase letters, digits and hyphens, at most {MaxKeyLength} characters");
            else if (!keys.Add(ManagedIndexIdentity.Normalise(key)))
                problems.Add($"{at}:Key is declared more than once");

            if (string.IsNullOrWhiteSpace(index.Name) || index.Name.Trim().Length > MaxNameLength)
                problems.Add($"{at}:Name is required and at most {MaxNameLength} characters");

            ValidateUrl(index, at, hostPolicy, problems);

            if (index.Branch is { } branch && (branch.Trim().Length == 0 || branch.Trim().Length > MaxBranchLength))
                problems.Add($"{at}:Branch must not be blank and at most {MaxBranchLength} characters");

            if (index.TokenRefusal is { } refusal)
                problems.Add(refusal);
            else if (index.Token is { } token && string.IsNullOrWhiteSpace(token))
                problems.Add($"{at}:Token must not be blank");
        }

        return problems;
    }

    public static IndexesConfig Build(ManagedIndexesOptions options) =>
        new(options.Indexes.Select(index =>
        {
            var key = ManagedIndexIdentity.Normalise(index.Key!);
            var url = index.Url!.Trim();
            var token = string.IsNullOrWhiteSpace(index.Token) ? null : new IndexToken(index.Token);
            Guid? credentialId = token is not null ? ManagedIndexIdentity.CredentialId(key)
                : string.Equals(url, SeedIds.OfficialIndexUrl, StringComparison.OrdinalIgnoreCase) ? SeedIds.OfficialIndexCredentialId
                : null;
            return new IndexConfig(
                ManagedIndexIdentity.RowId(key),
                index.Name!.Trim(),
                url,
                string.IsNullOrWhiteSpace(index.Branch) ? DefaultBranch : index.Branch.Trim(),
                index.Priority ?? 0,
                index.Enabled ?? true,
                credentialId,
                key,
                token);
        }).ToList());

    internal static ManagedIndexesOptions Bind(IConfigurationSection section, ManagedSecretBindings secrets)
    {
        var items = section.GetSection(nameof(ManagedIndexesOptions.Indexes)).GetChildren().ToList();
        var options = new ManagedIndexesOptions { Indexes = items.Select(item => item.Get<ManagedIndexOptions>() ?? new ManagedIndexOptions()).ToList() };
        for (var position = 0; position < items.Count; position++)
        {
            var index = options.Indexes[position];
            var secret = secrets.Resolve(FeatureKeys.Indexes, index.Key, nameof(ManagedIndexOptions.Token), items[position]);
            index.Token = secret.Value;
            index.TokenRefusal = secret.Refusal;
        }

        return options;
    }

    private static void ValidateUrl(ManagedIndexOptions index, string at, RepositoryHostPolicy hostPolicy, List<string> problems)
    {
        var url = (index.Url ?? string.Empty).Trim();
        if (url.Length == 0 || url.Length > MaxUrlLength
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            problems.Add($"{at}:Url must be an absolute http or https URL without credentials, at most {MaxUrlLength} characters");
            return;
        }

        var credentialed = !string.IsNullOrWhiteSpace(index.Token)
            || string.Equals(url, SeedIds.OfficialIndexUrl, StringComparison.OrdinalIgnoreCase);
        if (credentialed && !RepositoryAuthorization.IsHttps(url))
            problems.Add($"{at}:Url must be https while the index carries a token");
        if (!hostPolicy.IsAllowed(url))
            problems.Add($"{at}:Url host is not in Repositories:AllowedHosts");
    }
}
