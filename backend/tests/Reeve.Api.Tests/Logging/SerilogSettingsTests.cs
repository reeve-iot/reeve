using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Api.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Reeve.Api.Tests.Logging;

[Collection("Console sink")]
public sealed class SerilogSettingsTests
{
    [Fact]
    public void Default_level_and_overrides_decide_which_events_reach_the_sinks()
    {
        var options = Read(new()
        {
            ["Serilog:MinimumLevel:Default"] = "Warning",
            ["Serilog:MinimumLevel:Override:Reeve.Noisy"] = "Error",
            ["Serilog:MinimumLevel:Override:Reeve.Chatty"] = "debug",
        });
        var capture = new CapturingSink();
        using var logger = new LoggerConfiguration().ApplyRootSettings(options).WriteTo.Sink(capture).CreateLogger();

        logger.ForContext(Constants.SourceContextPropertyName, "Reeve.Other").Information("other info");
        logger.ForContext(Constants.SourceContextPropertyName, "Reeve.Other").Warning("other warning");
        logger.ForContext(Constants.SourceContextPropertyName, "Reeve.Noisy.Poller").Warning("noisy warning");
        logger.ForContext(Constants.SourceContextPropertyName, "Reeve.Noisy.Poller").Error("noisy error");
        logger.ForContext(Constants.SourceContextPropertyName, "Reeve.Chatty").Debug("chatty debug");
        logger.ForContext(Constants.SourceContextPropertyName, "Reeve.Chatty").Verbose("chatty verbose");

        capture.Messages.Should().BeEquivalentTo(["other warning", "noisy error", "chatty debug"]);
    }

    [Fact]
    public void Properties_and_destructuring_limits_shape_every_event()
    {
        var options = Read(new()
        {
            ["Serilog:Properties:Application"] = "Reeve.Api",
            ["Serilog:Destructuring:MaximumStringLength"] = "5",
            ["Serilog:Destructuring:MaximumCollectionCount"] = "2",
        });
        var capture = new CapturingSink();
        using var logger = new LoggerConfiguration().ApplyRootSettings(options).WriteTo.Sink(capture).CreateLogger();

        logger.Information("{@Device} {@Items}", new { Name = "abcdefghij" }, new[] { 1, 2, 3, 4 });

        var logEvent = capture.Events.Should().ContainSingle().Subject;
        logEvent.Properties["Application"].ToString().Should().Be("\"Reeve.Api\"");
        logEvent.Properties["Device"].Should().BeOfType<StructureValue>()
            .Which.Properties.Single().Value.ToString().Should().Be("\"abcd…\"");
        logEvent.Properties["Items"].Should().BeOfType<SequenceValue>().Which.Elements.Should().HaveCount(2);
    }

    [Fact]
    public void Console_sink_writes_with_the_configured_template()
    {
        var options = Read(new() { ["Serilog:Console:OutputTemplate"] = "<{Level:u3}> {Message:lj}{NewLine}" });

        var output = CaptureConsole(() =>
        {
            using var logger = new LoggerConfiguration().WriteToConfiguredSinks(options).CreateLogger();
            logger.Warning("disk {Percent}% full", 91);
        });

        output.Should().Be($"<WRN> disk 91% full{Environment.NewLine}");
    }

    [Fact]
    public void Disabled_console_sink_writes_nothing()
    {
        var options = Read(new() { ["Serilog:Console:Enabled"] = "false" });

        var output = CaptureConsole(() =>
        {
            using var logger = new LoggerConfiguration().WriteToConfiguredSinks(options).CreateLogger();
            logger.Warning("not written");
        });

        output.Should().BeEmpty();
    }

    [Fact]
    public async Task Loki_sink_pushes_labelled_events_with_credentials_and_tenant()
    {
        var options = Read(new()
        {
            ["Serilog:Console:Enabled"] = "false",
            ["Serilog:Loki:Uri"] = "http://loki.test:3100",
            ["Serilog:Loki:Labels:app"] = "reeve",
            ["Serilog:Loki:PropertiesAsLabels:0"] = "Replica",
            ["Serilog:Loki:Credentials:Login"] = "pusher",
            ["Serilog:Loki:Credentials:Password"] = "push-password",
            ["Serilog:Loki:Tenant"] = "home",
            ["Serilog:Loki:MinimumLevel"] = "Warning",
        });
        var handler = new RecordingHandler();

        using (var logger = new LoggerConfiguration().WriteToConfiguredSinks(options, handler).CreateLogger())
        {
            logger.Information("below the Loki level");
            logger.ForContext("Replica", "replica-1").Warning("boiler {State}", "offline");
        }

        var requests = await handler.Requests();
        requests.Should().NotBeEmpty();
        requests.Should().OnlyContain(request =>
            request.Uri == "http://loki.test:3100/loki/api/v1/push"
            && request.Authorization == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("pusher:push-password"))
            && request.Tenant == "home");
        var body = string.Concat(requests.Select(request => request.Body));
        body.Should().Contain("\"app\":\"reeve\"").And.Contain("\"Replica\":\"replica-1\"")
            .And.Contain("boiler").And.Contain("offline").And.NotContain("below the Loki level");
    }

    [Fact]
    public void Without_a_Loki_address_no_Loki_sink_is_built()
    {
        var options = Read(new() { ["Serilog:Console:Enabled"] = "false" });
        var handler = new RecordingHandler();

        using (var logger = new LoggerConfiguration().WriteToConfiguredSinks(options, handler).CreateLogger())
        {
            logger.Error("stays local");
        }

        handler.Count.Should().Be(0);
    }

    [Fact]
    public void Empty_configuration_keeps_information_level_and_the_console_sink()
    {
        var options = Read([]);

        options.MinimumLevel.Default.Should().Be(LogEventLevel.Information);
        options.Console.Enabled.Should().BeTrue();
        options.Loki.IsEnabled.Should().BeFalse();
    }

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Development.json")]
    [InlineData("appsettings.E2E.json")]
    public void Shipped_configuration_is_accepted(string file)
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(FindAppsettingsDirectory(), "appsettings.json"), optional: false)
            .AddJsonFile(Path.Combine(FindAppsettingsDirectory(), file), optional: false)
            .Build();

        var read = () => SerilogSettings.Read(configuration);

        read.Should().NotThrow();
    }

    [Theory]
    [InlineData("Serilog:Using:0", "Serilog.Sinks.Console")]
    [InlineData("Serilog:WriteTo:0:Name", "GrafanaLoki")]
    [InlineData("Serilog:WriteTo:1:Args:uri", "http://loki.test:3100")]
    [InlineData("Serilog:AuditTo:0:Name", "File")]
    [InlineData("Serilog:Enrich:0", "FromLogContext")]
    [InlineData("Serilog:Destructure:0:Name", "ToMaximumDepth")]
    [InlineData("Serilog:Filter:0:Name", "ByExcluding")]
    [InlineData("Serilog:LevelSwitches:$control", "Debug")]
    [InlineData("Serilog:MinimumLevel", "Debug")]
    [InlineData("Serilog:MinimumLevel:ControlledBy", "$control")]
    [InlineData("Serilog:Console:Theme", "Literate")]
    [InlineData("Serilog:Loki:Labels:app:nested", "reeve")]
    public void A_key_the_typed_configuration_does_not_read_refuses_start_up(string key, string value)
    {
        var read = () => Read(new() { [key] = value });

        read.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(key)
            .And.Contain("Serilog:MinimumLevel:Override:<name>")
            .And.Contain("Serilog:Loki:Uri")
            .And.Contain("Serilog:Console:OutputTemplate")
            .And.NotContain(value);
    }

    [Fact]
    public void A_refused_Loki_password_is_not_repeated_in_the_error()
    {
        var read = () => Read(new()
        {
            ["Serilog:WriteTo:0:Name"] = "GrafanaLoki",
            ["Serilog:WriteTo:0:Args:credentials:password"] = "s3cret-loki-password",
        });

        read.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Serilog:WriteTo:0:Args:credentials:password")
            .And.NotContain("s3cret-loki-password");
    }

    [Theory]
    [InlineData("Serilog:MinimumLevel:Default", "Loud")]
    [InlineData("Serilog:Loki:Uri", "loki:3100")]
    [InlineData("Serilog:Loki:Labels:app", "reeve")]
    [InlineData("Serilog:Loki:Credentials:Login", "pusher")]
    [InlineData("Serilog:Destructuring:MaximumDepth", "0")]
    [InlineData("Serilog:Console:OutputTemplate", "")]
    public void An_invalid_value_refuses_start_up(string key, string value)
    {
        var read = () => Read(new() { [key] = value });

        read.Should().Throw<InvalidOperationException>().Which.Message.Should().StartWith("Serilog is misconfigured");
    }

    private static SerilogOptions Read(Dictionary<string, string?> settings) =>
        SerilogSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

    private static string CaptureConsole(Action write)
    {
        var original = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            write();
        }
        finally
        {
            Console.SetOut(original);
        }

        return output.ToString();
    }

    private static string FindAppsettingsDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "backend", "src", "Reeve.Api");
            if (File.Exists(Path.Combine(candidate, "appsettings.json")))
                return candidate;
        }

        throw new DirectoryNotFoundException("Could not locate the shipped Reeve.Api appsettings files.");
    }

    private sealed class CapturingSink : ILogEventSink
    {
        private readonly ConcurrentQueue<LogEvent> events = new();

        public IReadOnlyList<LogEvent> Events => [.. events];

        public IReadOnlyList<string> Messages => [.. events.Select(logEvent => logEvent.RenderMessage())];

        public void Emit(LogEvent logEvent) => events.Enqueue(logEvent);
    }

    private sealed record LokiRequest(string Uri, string? Authorization, string? Tenant, string Body);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Task<LokiRequest>> requests = new();

        public int Count => requests.Count;

        public async Task<IReadOnlyList<LokiRequest>> Requests() => await Task.WhenAll(requests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var recorded = Record(request);
            requests.Enqueue(recorded);
            await recorded;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        private static async Task<LokiRequest> Record(HttpRequestMessage request)
        {
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync();
            if (request.Content?.Headers.ContentEncoding.Contains("gzip") == true)
            {
                using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
                using var plain = new MemoryStream();
                await gzip.CopyToAsync(plain);
                bytes = plain.ToArray();
            }

            return new LokiRequest(
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-Scope-OrgID", out var tenant) ? tenant.Single() : null,
                Encoding.UTF8.GetString(bytes));
        }
    }
}
