using Microsoft.Extensions.Configuration;

namespace Reeve.Api.Logging;

public static class SerilogConfigurationSplit
{
    public static IConfiguration ForRoot(IConfiguration configuration) => Build(configuration,
        key => !IsSinkSetting(key));

    public static IConfiguration ForConfiguredSinks(IConfiguration configuration) => Build(configuration,
        key => key.StartsWith("Serilog:Using", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Serilog:WriteTo", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Serilog:AuditTo", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Serilog:LevelSwitches", StringComparison.OrdinalIgnoreCase));

    private static bool IsSinkSetting(string key) =>
        key.StartsWith("Serilog:WriteTo", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("Serilog:AuditTo", StringComparison.OrdinalIgnoreCase);

    private static IConfiguration Build(IConfiguration source, Func<string, bool> include) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(source.AsEnumerable()
                .Where(pair => pair.Key.StartsWith("Serilog:", StringComparison.OrdinalIgnoreCase) && include(pair.Key)))
            .Build();
}
