using System.Text.Json;
using Serilog.Events;
using Serilog.Formatting;

namespace Reeve.Api.Logging;

public sealed class VictoriaLogsTextFormatter : ITextFormatter
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HashSet<string> SensitiveHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "X-API-Key",
        "X-Auth-Token",
        "Cookie",
        "Set-Cookie"
    };

    public void Format(LogEvent logEvent, TextWriter output)
    {
        var dict = new Dictionary<string, object?>();

        dict["_msg"] = logEvent.RenderMessage();
        dict["_time"] = logEvent.Timestamp.UtcDateTime.ToString("O");
        dict["level"] = logEvent.Level.ToString();

        foreach (var (key, value) in logEvent.Properties)
        {
            if (SensitiveHeaders.Contains(key))
            {
                dict[key] = "[REDACTED]";
            }
            else
            {
                dict[key] = ConvertPropertyValue(value);
            }
        }

        if (logEvent.Exception is not null)
        {
            dict["exception"] = logEvent.Exception.ToString();
        }

        output.WriteLine(JsonSerializer.Serialize(dict, _jsonOptions));
    }

    private static object? ConvertPropertyValue(LogEventPropertyValue value) => value switch
    {
        ScalarValue scalar => scalar.Value,
        SequenceValue seq => seq.Elements.Select(ConvertPropertyValue).ToList(),
        StructureValue structure => structure.Properties.ToDictionary(
            p => p.Name,
            p => SensitiveHeaders.Contains(p.Name) ? "[REDACTED]" : ConvertPropertyValue(p.Value)),
        DictionaryValue dict => dict.Elements.ToDictionary(
            kv => kv.Key.Value?.ToString() ?? "",
            kv => SensitiveHeaders.Contains(kv.Key.Value?.ToString() ?? "") ? "[REDACTED]" : ConvertPropertyValue(kv.Value)),
        _ => value.ToString()
    };
}
