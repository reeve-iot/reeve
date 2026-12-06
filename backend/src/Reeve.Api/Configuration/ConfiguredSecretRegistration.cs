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
            if (setting.Value is not null && (name.Contains("password", StringComparison.OrdinalIgnoreCase)
                || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || name.Contains("token", StringComparison.OrdinalIgnoreCase)
                || name.Contains("signingkey", StringComparison.OrdinalIgnoreCase)
                || name.Equals("kek", StringComparison.OrdinalIgnoreCase)))
                registry.RegisterPermanent(setting.Value);
            if (setting.Value is not null && (name.Equals("ConnectionString", StringComparison.OrdinalIgnoreCase)
                || setting.Key.StartsWith("ConnectionStrings:", StringComparison.OrdinalIgnoreCase) && setting.Key.Count(c => c == ':') == 1))
            {
                try
                {
                    if (setting.Key.StartsWith("ConnectionStrings:", StringComparison.OrdinalIgnoreCase))
                        registry.RegisterPermanent(new NpgsqlConnectionStringBuilder(setting.Value).Password);
                    else if (setting.Key.Equals("Redis:ConnectionString", StringComparison.OrdinalIgnoreCase))
                        registry.RegisterPermanent(ReeveRedisConfiguration.Parse(setting.Value).Password);
                }
                catch (ArgumentException) { }
            }
        }
    }
}
