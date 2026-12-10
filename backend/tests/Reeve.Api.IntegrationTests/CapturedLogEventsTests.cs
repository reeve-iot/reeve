using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Xunit;

namespace Reeve.Api.IntegrationTests;

public sealed class CapturedLogEventsTests
{
    private const string Invalid = "A pool gateway credential for '{PoolId}' is not valid.";
    private const string AnotherPool = "The pool gateway credential presented for '{PoolId}' belongs to another pool, '{OwnerPoolId}'.";

    [Fact]
    public void An_event_written_through_the_logging_bridge_is_matched_by_level_template_and_pool()
    {
        var sink = new CapturedLogEvents();
        Write(sink, log =>
        {
            log.LogWarning(Invalid, "garage");
            log.LogWarning(Invalid, "orchard");
            if (log.IsEnabled(LogLevel.Information))
            {
                log.LogInformation(Invalid, "garage");
            }
            log.LogWarning(AnotherPool, "garage", "orchard");
        });

        sink.Count(LogEventLevel.Warning, Invalid, "garage").Should().Be(1);
        sink.Count(LogEventLevel.Warning, Invalid, "orchard").Should().Be(1);
        sink.Count(LogEventLevel.Information, Invalid, "garage").Should().Be(1);
        sink.Count(LogEventLevel.Warning, Invalid, "stable").Should().Be(0);
        sink.Count(LogEventLevel.Warning, AnotherPool, "garage", "orchard").Should().Be(1);
        sink.Count(LogEventLevel.Warning, AnotherPool, "garage", "garage").Should().Be(0);
    }

    private static void Write(CapturedLogEvents sink, Action<Microsoft.Extensions.Logging.ILogger> write)
    {
        var serilog = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        using var provider = new SerilogLoggerProvider(serilog);
        write(provider.CreateLogger("Reeve.Pools.Gateway"));
    }
}
