using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Serilog;
using Serilog.Events;
using Reeve.Api.Diagnostics;

namespace Reeve.Api.IntegrationTests.Diagnostics;

public sealed class DiagnosticsLogBufferSinkCaptureTests
{
    private static (ILogger Logger, DiagnosticsLogBuffer Buffer) BuildLoggerWithBuffer(
        LogEventLevel minimumLevel = LogEventLevel.Verbose,
        int maxLines = 1000,
        long maxBytes = 5_000_000)
    {
        var buffer = new DiagnosticsLogBuffer(maxLines, maxBytes);
        var sink = new DiagnosticsLogBufferSink(buffer, new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var logger = new LoggerConfiguration()
            .MinimumLevel.Is(minimumLevel)
            .WriteTo.Sink(sink)
            .CreateLogger();
        return (logger, buffer);
    }

    [Fact]
    public void Information_message_is_captured_with_rendered_text()
    {
        var (logger, buffer) = BuildLoggerWithBuffer();

        logger.Information("Hello {Name}", "World");

        var entry = buffer.Snapshot(since: null, maxLines: 100, out _).Should().ContainSingle().Subject;
        entry.Message.Should().Contain("Hello").And.Contain("World");
        entry.Level.Should().BeEquivalentTo("Information", "level should round-trip in some recognisable form");
        entry.SizeBytes.Should().BeGreaterThan(0);
    }

    [Fact]
    public void All_levels_are_captured()
    {
        var (logger, buffer) = BuildLoggerWithBuffer(LogEventLevel.Verbose);

        logger.Verbose("verbose-line");
        logger.Debug("debug-line");
        logger.Information("info-line");
        logger.Warning("warn-line");
        logger.Error("error-line");
        logger.Fatal("fatal-line");

        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);
        snapshot.Should().HaveCount(6);
        snapshot.Select(e => e.Message)
            .Should().BeEquivalentTo(new[] { "verbose-line", "debug-line", "info-line", "warn-line", "error-line", "fatal-line" });
    }

    [Fact]
    public void Scalar_properties_are_stringified_into_the_dictionary()
    {
        var (logger, buffer) = BuildLoggerWithBuffer();

        logger.Information("User {UserId} logged in with score {Score} active={Active}", 42, 3.14, true);

        var entry = buffer.Snapshot(since: null, maxLines: 100, out _).Should().ContainSingle().Subject;
        entry.Properties.Should().ContainKey("UserId");
        entry.Properties["UserId"].Should().Contain("42");
        entry.Properties.Should().ContainKey("Score");
        entry.Properties["Score"].Should().Contain("3.14");
        entry.Properties.Should().ContainKey("Active");
        entry.Properties["Active"]!.ToLowerInvariant().Should().Contain("true");
    }

    [Fact]
    public void Null_property_value_is_preserved()
    {
        var (logger, buffer) = BuildLoggerWithBuffer();

        string? nullName = null;
        logger.Information("Caller was {Name}", nullName);

        var entry = buffer.Snapshot(since: null, maxLines: 100, out _).Should().ContainSingle().Subject;
        entry.Properties.Should().ContainKey("Name");
    }

    [Fact]
    public void Structured_property_is_stringified_via_Serilog_render_form()
    {
        var (logger, buffer) = BuildLoggerWithBuffer();
        var nested = new { Inner = "deep", Count = 7 };

        logger.Information("Payload was {@Payload}", nested);

        var entry = buffer.Snapshot(since: null, maxLines: 100, out _).Should().ContainSingle().Subject;
        entry.Properties.Should().ContainKey("Payload");
        var rendered = entry.Properties["Payload"];
        rendered.Should().NotBeNull();
        rendered!.Should().Contain("Inner").And.Contain("deep").And.Contain("7");
    }

    [Fact]
    public void Exception_is_captured_in_dedicated_field()
    {
        var (logger, buffer) = BuildLoggerWithBuffer();
        InvalidOperationException boom;
        try
        {
            throw new InvalidOperationException("boom-detail");
        }
        catch (InvalidOperationException ex)
        {
            boom = ex;
        }

        logger.Error(boom, "failed to do thing");

        var entry = buffer.Snapshot(since: null, maxLines: 100, out _).Should().ContainSingle().Subject;
        entry.Exception.Should().NotBeNull();
        entry.Exception!.Should().Contain("InvalidOperationException").And.Contain("boom-detail");
    }

    [Fact]
    public void Secret_string_is_captured_verbatim_and_not_redacted()
    {
        var (logger, buffer) = BuildLoggerWithBuffer();
        const string sentinel = "pat_TESTSECRET123";

        logger.Information("Authenticating with token {Token}", sentinel);

        var snapshot = buffer.Snapshot(since: null, maxLines: 100, out _);
        var concatenated = string.Concat(
            snapshot.Select(e => e.Message + " " + string.Join(" ", e.Properties.Select(p => $"{p.Key}={p.Value}")))
        );
        concatenated.Should().Contain(sentinel, "the inspection primitive contract: the sink does not redact");
    }

    [Fact]
    public void Entry_SizeBytes_includes_at_least_message_plus_overhead_constant()
    {
        var (logger, buffer) = BuildLoggerWithBuffer();

        logger.Information("hello");

        var entry = buffer.Snapshot(since: null, maxLines: 100, out _).Should().ContainSingle().Subject;
        entry.SizeBytes.Should().BeGreaterThanOrEqualTo(5 + DiagnosticsLogBuffer.PerEntryOverheadBytes);
    }
}
