using Serilog.Events;

namespace Reeve.Api.Logging;

public sealed class SerilogOptions
{
    public const string SectionName = "Serilog";

    public SerilogMinimumLevelOptions MinimumLevel { get; set; } = new();

    public SerilogConsoleOptions Console { get; set; } = new();

    public SerilogLokiOptions Loki { get; set; } = new();

    public SerilogDestructuringOptions Destructuring { get; set; } = new();

    public Dictionary<string, string> Properties { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class SerilogMinimumLevelOptions
{
    public LogEventLevel Default { get; set; } = LogEventLevel.Information;

    public Dictionary<string, LogEventLevel> Override { get; set; } = new(StringComparer.Ordinal);
}

public sealed class SerilogConsoleOptions
{
    public const string DefaultOutputTemplate =
        "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}";

    public bool Enabled { get; set; } = true;

    public string OutputTemplate { get; set; } = DefaultOutputTemplate;
}

public sealed class SerilogLokiOptions
{
    public string? Uri { get; set; }

    public Dictionary<string, string> Labels { get; set; } = new(StringComparer.Ordinal);

    public List<string> PropertiesAsLabels { get; set; } = [];

    public SerilogLokiCredentials Credentials { get; set; } = new();

    public string? Tenant { get; set; }

    public LogEventLevel MinimumLevel { get; set; } = LogEventLevel.Verbose;

    public bool IsEnabled => !string.IsNullOrWhiteSpace(Uri);
}

public sealed class SerilogLokiCredentials
{
    public string? Login { get; set; }

    public string? Password { get; set; }
}

public sealed class SerilogDestructuringOptions
{
    public int MaximumDepth { get; set; } = 4;

    public int MaximumStringLength { get; set; } = 100;

    public int MaximumCollectionCount { get; set; } = 10;
}
