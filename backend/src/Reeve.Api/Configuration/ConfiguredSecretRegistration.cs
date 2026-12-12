using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;
using Npgsql;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Observability;

namespace Reeve.Api.Configuration;

internal static class ConfiguredSecretRegistration
{
    internal static IDisposable Track(IConfiguration configuration, KnownSecretRegistry registry)
    {
        Register(configuration, registry);
        return ChangeToken.OnChange(configuration.GetReloadToken, () => Register(configuration, registry));
    }

    internal static void Register(IConfiguration configuration, KnownSecretRegistry registry)
    {
        foreach (var setting in configuration.AsEnumerable())
        {
            var name = setting.Key.Split(':').LastOrDefault() ?? setting.Key;
            if (setting.Value is not null && IsSecretName(name))
                registry.RegisterPermanent(setting.Value);
            if (setting.Value is not null && IsConnectionStringSetting(name, setting.Key))
                RegisterConnectionPassword(registry, setting.Key, setting.Value);
        }
    }

    private static bool IsSecretName(string name) =>
        name.Contains("password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("token", StringComparison.OrdinalIgnoreCase)
        || name.Contains("signingkey", StringComparison.OrdinalIgnoreCase)
        || name.Equals("kek", StringComparison.OrdinalIgnoreCase);

    private static bool IsConnectionStringSetting(string name, string key) =>
        name.Equals("ConnectionString", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("ConnectionStrings:", StringComparison.OrdinalIgnoreCase) && key.Count(c => c == ':') == 1;

    private static void RegisterConnectionPassword(KnownSecretRegistry registry, string key, string value)
    {
        try
        {
            if (key.StartsWith("ConnectionStrings:", StringComparison.OrdinalIgnoreCase))
                registry.RegisterPermanent(new NpgsqlConnectionStringBuilder(value).Password);
            else if (key.Equals("Redis:ConnectionString", StringComparison.OrdinalIgnoreCase))
                registry.RegisterPermanent(ReeveRedisConfiguration.Parse(value).Password);
        }
        catch (ArgumentException) { }
    }
}
