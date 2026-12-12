using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.External;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class ManagedPoolsOptions
{
    public const string SectionName = "Pools";

    public List<ManagedPoolOptions> Pools { get; set; } = [];
}

public sealed class ManagedPoolOptions
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Token { get; set; }

    public List<string?>? Types { get; set; }

    public int? RequiredProcesses { get; set; }

    internal string? TokenRefusal { get; set; }
}

public sealed class DeclaredPoolToken(string raw)
{
    public string Raw { get; } = raw;

    public string Hash => PoolTokens.Hash(Raw);

    public override string ToString() => "[redacted]";
}

public sealed record PoolConfig(
    string Id, string Name, DeclaredPoolToken Token, IReadOnlyList<string> Types,
    int RequiredProcesses = PluginPool.DefaultRequiredProcesses);

public sealed record PoolsConfig(IReadOnlyList<PoolConfig> Pools);

public static class ManagedPools
{
    public const int MaxTypeIdLength = 256;

    public static IServiceCollection AddManagedPools(this IServiceCollection services, IConfiguration configuration)
    {
        if (services.AddManagedSection(configuration, FeatureKeys.PluginPools, ManagedPoolsOptions.SectionName))
        {
            services.AddManagedFeatureConfig(FeatureKeys.PluginPools, configuration, CreateBinding(configuration));
        }
        else
        {
            services.AddTableBackedFeatureConfig<PoolsConfig>(FeatureKeys.PluginPools);
        }

        return services;
    }

    public static ManagedFeatureBinding<ManagedPoolsOptions, PoolsConfig> CreateBinding(IConfiguration configuration) =>
        new(
            ManagedPoolsOptions.SectionName,
            options => Validate(options, IsClustered(configuration), DefaultToken(configuration)),
            Build,
            services =>
            {
                var secrets = services.GetRequiredService<IKnownSecretRegistry>();
                return config =>
                {
                    foreach (var pool in config.Pools)
                    {
                        secrets.Register($"managed-pool:{pool.Id}", pool.Token.Raw);
                    }
                };
            },
            Bind,
            readAtStartOnly: true);

    public static IReadOnlyList<string> Validate(ManagedPoolsOptions options, bool clustered, string? defaultToken = null)
    {
        var problems = new List<string>();
        if (clustered && options.Pools.Count > 0)
        {
            problems.Add(
                "a clustered host runs the default pool only, so no pool can be declared; "
                + "remove the declared pools or unset Coordination:Clustered");
        }

        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var tokens = new Dictionary<string, int>(StringComparer.Ordinal);
        var types = new Dictionary<string, (int Pool, int Type)>(StringComparer.Ordinal);
        for (var position = 0; position < options.Pools.Count; position++)
        {
            var pool = options.Pools[position];
            var at = $"Pools:{position}";
            ValidateId(pool, at, position, ids, problems);
            if (pool.Name is not null && !PoolNames.TryNormalise(pool.Name, out _))
            {
                problems.Add($"{at}:Name: {PoolRequestRefusals.PoolNameRuleText}");
            }

            if (pool.RequiredProcesses is { } required && !PluginPool.IsRequiredProcesses(required))
            {
                problems.Add($"{at}:RequiredProcesses: {PluginPool.RequiredProcessesRuleText}");
            }

            ValidateToken(pool, at, position, tokens, defaultToken, problems);
            ValidateTypes(pool, at, position, types, problems);
        }

        return problems;
    }

    public static PoolsConfig Build(ManagedPoolsOptions options) =>
        new(options.Pools.Select(pool => new PoolConfig(
            pool.Id!,
            PoolNames.TryNormalise(pool.Name, out var name) ? name : pool.Id!,
            new DeclaredPoolToken(pool.Token!),
            (pool.Types ?? []).Select(type => type!).ToList(),
            pool.RequiredProcesses ?? PluginPool.DefaultRequiredProcesses)).ToList());

    internal static ManagedPoolsOptions Bind(IConfigurationSection section, ManagedSecretBindings secrets)
    {
        var items = section.GetSection(nameof(ManagedPoolsOptions.Pools)).GetChildren().ToList();
        var options = new ManagedPoolsOptions { Pools = items.Select(item => item.Get<ManagedPoolOptions>() ?? new ManagedPoolOptions()).ToList() };
        for (var position = 0; position < items.Count; position++)
        {
            var pool = options.Pools[position];
            var secret = secrets.Resolve(FeatureKeys.PluginPools, pool.Id, nameof(ManagedPoolOptions.Token), items[position]);
            pool.Token = secret.Value;
            pool.TokenRefusal = secret.Refusal;
        }

        return options;
    }

    private static string? DefaultToken(IConfiguration configuration) =>
        configuration[$"{PluginPoolsOptions.SectionName}:Default:{nameof(DefaultPoolOptions.Token)}"];

    private static bool IsClustered(IConfiguration configuration) =>
        OwnershipCoordinationMode.IsClusteredBy(configuration.GetSection(CoordinationOptions.SectionName).Get<CoordinationOptions>());

    private static void ValidateId(ManagedPoolOptions pool, string at, int position, Dictionary<string, int> ids, List<string> problems)
    {
        if (!PluginPool.HasShape(pool.Id))
        {
            problems.Add($"{at}:Id is not a pool id. {PluginPool.ShapeText}");
        }
        else if (string.Equals(pool.Id, PluginPool.ReservedId, StringComparison.Ordinal))
        {
            problems.Add($"{at}:Id is the reserved id of the default pool, which has no declaration");
        }
        else if (!ids.TryAdd(pool.Id, position))
        {
            problems.Add($"{at}:Id repeats Pools:{ids[pool.Id]}:Id");
        }
    }

    private static void ValidateToken(ManagedPoolOptions pool, string at, int position, Dictionary<string, int> tokens, string? defaultToken, List<string> problems)
    {
        if (pool.TokenRefusal is { } refusal)
        {
            problems.Add(refusal);
        }
        else if (pool.Token is null)
        {
            problems.Add($"{at}:Token is required: declare one of Token, Token_FILE and Token_REF");
        }
        else if (!PoolTokens.TryParse(pool.Token))
        {
            problems.Add($"{at}:Token is not a pool token: it is rpt_ followed by 43 URL-safe base64 characters");
        }
        else if (defaultToken is not null && PoolTokens.Same(pool.Token, defaultToken))
        {
            problems.Add(PoolTokens.SharedWithDefault(at));
        }
        else if (!tokens.TryAdd(pool.Token, position))
        {
            problems.Add($"{at}:Token is the token of Pools:{tokens[pool.Token]}; every pool has a token of its own");
        }
    }

    private static void ValidateTypes(
        ManagedPoolOptions pool, string at, int position, Dictionary<string, (int Pool, int Type)> types, List<string> problems)
    {
        var declared = pool.Types ?? [];
        for (var typePosition = 0; typePosition < declared.Count; typePosition++)
        {
            var name = $"{at}:Types:{typePosition}";
            var type = declared[typePosition];
            if (string.IsNullOrWhiteSpace(type))
            {
                problems.Add($"{name} is blank");
            }
            else if (type.Length > MaxTypeIdLength)
            {
                problems.Add($"{name} is longer than {MaxTypeIdLength} characters");
            }
            else if (!PluginTypeIdForm.IsCanonical(type))
            {
                problems.Add($"{name} '{type}' is not a plugin type id as installed: {PluginTypeIdForm.Rule}");
            }
            else if (!types.TryAdd(type, (position, typePosition)))
            {
                var first = types[type];
                problems.Add($"{name} is a type that Pools:{first.Pool}:Types:{first.Type} declares already");
            }
        }
    }
}
