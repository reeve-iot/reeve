using System.Collections.Generic;
using AwesomeAssertions;
using Serilog.Events;
using Serilog.Parsing;
using Reeve.Api.Diagnostics;

namespace Reeve.Api.IntegrationTests.Diagnostics;

public sealed class DiagnosticsLogBufferSinkTests
{
    [Fact]
    public void Emit_writes_rendered_message_into_buffer()
    {
        var buffer = new DiagnosticsLogBuffer();
        var sink = new DiagnosticsLogBufferSink(buffer, new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var logEvent = MakeLogEvent(LogEventLevel.Information, "Hello {Name}", ("Name", "world"));
        sink.Emit(logEvent);

        buffer.Count.Should().Be(1);
        var snapshot = buffer.Snapshot(since: null, maxLines: 10, out _);
        var entry = snapshot.Single();
        entry.Message.Should().Contain("world", "the templated property should be rendered into the message text");
        entry.Level.Should().Be("Information");
    }

    [Fact]
    public void Emit_captures_structured_properties()
    {
        var buffer = new DiagnosticsLogBuffer();
        var sink = new DiagnosticsLogBufferSink(buffer, new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        sink.Emit(MakeLogEvent(LogEventLevel.Warning, "Failed for {UserId}", ("UserId", "user-42")));

        var entry = buffer.Snapshot(since: null, maxLines: 10, out _).Single();
        entry.Properties.Should().ContainKey("UserId");
        entry.Properties["UserId"].Should().Be("user-42");
    }

    [Fact]
    public void Emit_attaches_exception_string()
    {
        var buffer = new DiagnosticsLogBuffer();
        var sink = new DiagnosticsLogBufferSink(buffer, new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var ex = new InvalidOperationException("boom!");
        sink.Emit(MakeLogEvent(LogEventLevel.Error, "Failure", exception: ex));

        var entry = buffer.Snapshot(since: null, maxLines: 10, out _).Single();
        entry.Exception.Should().NotBeNull();
        entry.Exception!.Should().Contain("boom!");
    }

    [Fact]
    public void Emit_with_no_properties_uses_empty_dictionary()
    {
        var buffer = new DiagnosticsLogBuffer();
        var sink = new DiagnosticsLogBufferSink(buffer, new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        sink.Emit(MakeLogEvent(LogEventLevel.Debug, "no-args"));

        var entry = buffer.Snapshot(since: null, maxLines: 10, out _).Single();
        entry.Properties.Should().BeEmpty();
    }

    [Fact]
    public void Emit_size_accounting_grows_with_message_length()
    {
        var buffer = new DiagnosticsLogBuffer();
        var sink = new DiagnosticsLogBufferSink(buffer, new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        sink.Emit(MakeLogEvent(LogEventLevel.Information, "short"));
        var shortBytes = buffer.CurrentBytes;
        buffer.Clear();

        sink.Emit(MakeLogEvent(LogEventLevel.Information, new string('x', 4096)));
        var longBytes = buffer.CurrentBytes;

        longBytes.Should().BeGreaterThan(shortBytes,
            "the per-entry byte accounting must scale with the rendered message length so the byte cap works");
    }

    [Fact]
    public void Emit_with_secret_in_message_preserves_secret_so_e2e_can_assert_redaction()
    {
        var buffer = new DiagnosticsLogBuffer();
        var sink = new DiagnosticsLogBufferSink(buffer, new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        const string forbiddenSecret = "pat_abc123def456";
        sink.Emit(MakeLogEvent(LogEventLevel.Information, "Issued token {Token}", ("Token", forbiddenSecret)));

        var entry = buffer.Snapshot(since: null, maxLines: 10, out _).Single();
        entry.Message.Should().Contain(forbiddenSecret, "the buffer must not redact — e2e grep depends on the raw line");
    }

    private static LogEvent MakeLogEvent(
        LogEventLevel level,
        string template,
        params (string Name, object? Value)[] properties)
    {
        return MakeLogEvent(level, template, exception: null, properties);
    }

    private static LogEvent MakeLogEvent(
        LogEventLevel level,
        string template,
        Exception? exception,
        params (string Name, object? Value)[] properties)
    {
        var parser = new MessageTemplateParser();
        var messageTemplate = parser.Parse(template);
        var logEventProperties = properties
            .Select(p => new LogEventProperty(p.Name, new ScalarValue(p.Value)))
            .ToList();
        return new LogEvent(
            DateTimeOffset.UtcNow,
            level,
            exception,
            messageTemplate,
            logEventProperties);
    }
}
