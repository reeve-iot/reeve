using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Api.Logging;
using Serilog;
using Xunit;

namespace Reeve.Api.Tests;

[Collection("Console sink")]
public sealed class CompilationSweepOutputTests
{
    [Fact]
    public void In_a_sweep_the_console_log_sink_writes_to_stderr_and_stdout_carries_only_the_report()
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var report = CompilationSweepCommand.ClaimStandardOutput();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Serilog:Using:0"] = "Serilog.Sinks.Console",
                ["Serilog:WriteTo:0:Name"] = "Console",
                ["Serilog:WriteTo:0:Args:outputTemplate"] = "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}"
            }).Build();
            using (var logger = new LoggerConfiguration()
                .ReadFrom.Configuration(SerilogConfigurationSplit.ForConfiguredSinks(configuration))
                .CreateLogger())
            {
                logger.Information("Applying migration {Migration}", "Reeve600WorkflowV8");
            }
            Console.WriteLine("a stray boot line");
            report.WriteLine("""{ "ran": true }""");
            report.Flush();

            JsonDocument.Parse(stdout.ToString()).RootElement.GetProperty("ran").GetBoolean().Should().BeTrue();
            stderr.ToString().Should().Contain("Applying migration").And.Contain("a stray boot line");
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }
}
