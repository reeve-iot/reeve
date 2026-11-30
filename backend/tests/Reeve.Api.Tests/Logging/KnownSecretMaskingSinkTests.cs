using AwesomeAssertions;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Reeve.Api.Logging;
using Reeve.Infrastructure.Observability;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace Reeve.Api.Tests.Logging;

[CollectionDefinition("Console sink", DisableParallelization = true)]
public sealed class ConsoleSinkCollection { }

[Collection("Console sink")]
public sealed class KnownSecretMaskingSinkTests
{
    [Fact]
    public void Rewritten_event_keeps_trace_ids_and_message_template()
    {
        var registry = new KnownSecretRegistry();
        registry.Register("token", "secret@value");
        var capture = new CapturingSink();
        using var downstream = new LoggerConfiguration().WriteTo.Sink(capture).CreateLogger();
        using var sink = new KnownSecretMaskingSink(downstream, registry);
        var traceId = ActivityTraceId.CreateRandom();
        var spanId = ActivitySpanId.CreateRandom();
        var template = new MessageTemplateParser().Parse("credential {Credential}");
        var evt = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Warning, null, template,
            [new LogEventProperty("Credential", new ScalarValue("secret@value"))], traceId, spanId);

        sink.Emit(evt);

        capture.Event.Should().NotBeNull();
        capture.Event!.TraceId.Should().Be(traceId);
        capture.Event.SpanId.Should().Be(spanId);
        capture.Event.MessageTemplate.Should().BeSameAs(template);
        capture.Event.RenderMessage().Should().Be("credential \"***\"");
    }

    [Fact]
    public void Literal_match_keeps_masked_structured_properties()
    {
        var registry = new KnownSecretRegistry();
        registry.Register("literal-secret");
        var capture = new CapturingSink();
        using var downstream = new LoggerConfiguration().WriteTo.Sink(capture).CreateLogger();
        using var sink = new KnownSecretMaskingSink(downstream, registry);
        var evt = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null,
            new MessageTemplateParser().Parse("literal-secret"),
            [new LogEventProperty("Context", new ScalarValue("context-value"))]);

        sink.Emit(evt);

        capture.Event.Should().NotBeNull();
        capture.Event!.Properties.Should().ContainKey("Context");
        capture.Event.Properties["Context"].ToString().Should().Be("\"context-value\"");
        capture.Event.RenderMessage().Should().Be("***");
    }

    [Fact]
    public void Masks_message_properties_and_exception_before_configuration_sink_receives_event()
    {
        const string secret = "secret@value";
        var registry = new KnownSecretRegistry();
        registry.Register("test-secret", secret);
        var original = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Serilog:Using:0"] = "Serilog.Sinks.Console",
                ["Serilog:WriteTo:0:Name"] = "Console",
                ["Serilog:WriteTo:0:Args:outputTemplate"] = "{Message:lj}|{Properties:j}|{Exception}{NewLine}"
            }).Build();
            using var configuredSink = new LoggerConfiguration()
                .ReadFrom.Configuration(SerilogConfigurationSplit.ForConfiguredSinks(configuration))
                .CreateLogger();
            using var logger = new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.Sink(new KnownSecretMaskingSink(configuredSink, registry))
                .CreateLogger();

            logger.Information("literal secret@value; encoded secret%40value; base64 {Credential}",
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)));
            logger.Information("structured credential {Credential}", secret);
            logger.Warning("Call to {Url} failed", new Uri("https://h/cb?token=secret%40value"));
            logger.Error(new InvalidOperationException($"failure: secret%40value"), "operation failed");

            output.ToString().Should().NotContain(secret);
            output.ToString().Should().NotContain("secret%40value");
            output.ToString().Should().NotContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)));
            output.ToString().Should().Contain("***");
            output.ToString().Should().Contain("System.InvalidOperationException");
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    private sealed class CapturingSink : ILogEventSink
    {
        public LogEvent? Event { get; private set; }
        public void Emit(LogEvent logEvent) => Event = logEvent;
    }
}
