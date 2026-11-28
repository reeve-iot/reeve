using System.IO;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Observability;

namespace Reeve.Api.Logging;

public sealed class StartupLogBufferSink : ILogEventSink
{
    private static readonly MessageTemplateTextFormatter Formatter = new("{Message:lj}");

    private readonly StartupLogBuffer buffer;
    private readonly IKnownSecretRegistry knownSecrets;

    public StartupLogBufferSink(StartupLogBuffer buffer, IKnownSecretRegistry knownSecrets)
    {
        this.buffer = buffer;
        this.knownSecrets = knownSecrets;
    }

    public void Emit(LogEvent logEvent)
    {
        using var writer = new StringWriter();
        Formatter.Format(logEvent, writer);
        var entry = new StartupLogEntry(
            logEvent.Timestamp,
            logEvent.Level.ToString(),
            knownSecrets.Mask(writer.ToString()),
            logEvent.Exception is null ? null : knownSecrets.Mask(logEvent.Exception.ToString()));
        buffer.Append(entry);
    }
}
