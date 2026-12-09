namespace Reeve.Api.Logging;

public static class SerilogSettings
{
    private static readonly SupportedKey[] SupportedKeys =
    [
        new("MinimumLevel:Default", false),
        new("MinimumLevel:Override", true),
        new("Console:Enabled", false),
        new("Console:OutputTemplate", false),
        new("Loki:Uri", false),
        new("Loki:Labels", true),
        new("Loki:PropertiesAsLabels", true),
        new("Loki:Credentials:Login", false),
        new("Loki:Credentials:Password", false),
        new("Loki:Tenant", false),
        new("Loki:MinimumLevel", false),
        new("Destructuring:MaximumDepth", false),
        new("Destructuring:MaximumStringLength", false),
        new("Destructuring:MaximumCollectionCount", false),
        new("Properties", true),
    ];

    public static string SupportedKeyList => string.Join(", ", SupportedKeys.Select(key => key.Display));

    public static SerilogOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection(SerilogOptions.SectionName);
        var unsupported = section.AsEnumerable()
            .Where(setting => setting.Value is not null && !IsSupported(setting.Key))
            .Select(setting => setting.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unsupported.Count > 0)
            throw new InvalidOperationException(
                $"Serilog configuration sets keys this release does not read: {string.Join(", ", unsupported)}. " +
                "The host builds its log sinks in code; Serilog:Using, Serilog:WriteTo, Serilog:AuditTo, " +
                "Serilog:Enrich, Serilog:Destructure, Serilog:Filter and Serilog:LevelSwitches are not read. " +
                $"Remove these keys or move their settings to the supported keys: {SupportedKeyList}. " +
                "See the Logging section of docs/operations/configuration.md.");

        var options = new SerilogOptions();
        try
        {
            section.Bind(options);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Serilog is misconfigured: {ex.Message}", ex);
        }

        var problems = Validate(options);
        if (problems.Count > 0)
            throw new InvalidOperationException($"Serilog is misconfigured: {string.Join(" ", problems)}");
        return options;
    }

    private static bool IsSupported(string key)
    {
        if (key.Equals(SerilogOptions.SectionName, StringComparison.OrdinalIgnoreCase)) return false;
        var relative = key[(SerilogOptions.SectionName.Length + 1)..];
        return SupportedKeys.Any(supported => supported.Matches(relative));
    }

    private static List<string> Validate(SerilogOptions options)
    {
        var problems = new List<string>();
        if (options.Console.Enabled && string.IsNullOrWhiteSpace(options.Console.OutputTemplate))
            problems.Add("Serilog:Console:OutputTemplate must not be empty while the console sink is enabled.");

        var loki = options.Loki;
        if (loki.IsEnabled)
        {
            if (!System.Uri.TryCreate(loki.Uri, UriKind.Absolute, out var uri)
                || (uri.Scheme != System.Uri.UriSchemeHttp && uri.Scheme != System.Uri.UriSchemeHttps))
                problems.Add("Serilog:Loki:Uri must be an absolute http or https address of the Loki server.");
        }
        else if (loki.Labels.Count > 0 || loki.PropertiesAsLabels.Count > 0 || loki.Tenant is not null
            || loki.Credentials.Login is not null || loki.Credentials.Password is not null)
        {
            problems.Add("Serilog:Loki settings are set without Serilog:Loki:Uri, so no Loki sink would use them.");
        }

        if (string.IsNullOrEmpty(loki.Credentials.Login) != string.IsNullOrEmpty(loki.Credentials.Password))
            problems.Add("Serilog:Loki:Credentials needs both Login and Password, or neither.");

        var destructuring = options.Destructuring;
        if (destructuring.MaximumDepth < 1)
            problems.Add("Serilog:Destructuring:MaximumDepth must be at least 1.");
        if (destructuring.MaximumStringLength < 2)
            problems.Add("Serilog:Destructuring:MaximumStringLength must be at least 2.");
        if (destructuring.MaximumCollectionCount < 1)
            problems.Add("Serilog:Destructuring:MaximumCollectionCount must be at least 1.");
        return problems;
    }

    private sealed record SupportedKey(string Path, bool HasNamedChildren)
    {
        public string Display => HasNamedChildren
            ? $"{SerilogOptions.SectionName}:{Path}:<name>"
            : $"{SerilogOptions.SectionName}:{Path}";

        public bool Matches(string relativeKey) => HasNamedChildren
            ? relativeKey.Length > Path.Length + 1
                && relativeKey.StartsWith(Path + ":", StringComparison.OrdinalIgnoreCase)
                && !relativeKey.AsSpan(Path.Length + 1).Contains(':')
            : relativeKey.Equals(Path, StringComparison.OrdinalIgnoreCase);
    }
}
