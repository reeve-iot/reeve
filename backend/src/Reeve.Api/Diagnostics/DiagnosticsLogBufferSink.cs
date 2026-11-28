using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Observability;

namespace Reeve.Api.Diagnostics;

public sealed class DiagnosticsLogBufferSink : ILogEventSink
{
    private static readonly MessageTemplateTextFormatter MessageFormatter = new("{Message:lj}");

    private readonly DiagnosticsLogBuffer buffer;
    private readonly IKnownSecretRegistry knownSecrets;

    public DiagnosticsLogBufferSink(DiagnosticsLogBuffer buffer, IKnownSecretRegistry knownSecrets)
    {
        this.buffer = buffer;
        this.knownSecrets = knownSecrets;
    }

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        string message;
        using (var writer = new StringWriter(CultureInfo.InvariantCulture))
        {
            MessageFormatter.Format(logEvent, writer);
            message = knownSecrets.Mask(writer.ToString());
        }

        var exception = logEvent.Exception is null ? null : knownSecrets.Mask(logEvent.Exception.ToString());

        IReadOnlyDictionary<string, string?> properties;
        if (logEvent.Properties.Count == 0)
        {
            properties = EmptyProperties;
        }
        else
        {
            var dict = new Dictionary<string, string?>(logEvent.Properties.Count, StringComparer.Ordinal);
            foreach (var (key, value) in logEvent.Properties)
            {
                var rendered = RenderPropertyValue(value);
                dict[key] = rendered is null ? null : knownSecrets.Mask(rendered);
            }
            properties = dict;
        }

        var sizeBytes = ComputeSize(message, exception, properties);

        var entry = new DiagnosticsLogEntry(
            logEvent.Timestamp,
            logEvent.Level.ToString(),
            message,
            exception,
            properties,
            sizeBytes);

        buffer.Append(entry);
    }

    private static readonly IReadOnlyDictionary<string, string?> EmptyProperties =
        new Dictionary<string, string?>(0, StringComparer.Ordinal);

    private static string? RenderPropertyValue(LogEventPropertyValue value)
    {
        if (value is ScalarValue scalar)
        {
            return scalar.Value switch
            {
                null => null,
                string s => s,
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                var other => other.ToString(),
            };
        }

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        value.Render(writer);
        return writer.ToString();
    }

    private static int ComputeSize(string message, string? exception, IReadOnlyDictionary<string, string?> properties)
    {
        var size = DiagnosticsLogBuffer.PerEntryOverheadBytes
                   + Encoding.UTF8.GetByteCount(message);
        if (exception is not null)
        {
            size += Encoding.UTF8.GetByteCount(exception);
        }
        foreach (var (key, value) in properties)
        {
            size += Encoding.UTF8.GetByteCount(key);
            if (value is not null)
            {
                size += Encoding.UTF8.GetByteCount(value);
            }
        }
        return size;
    }
}
