using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Api.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Reeve.Api.Tests.Configuration;

public sealed class HttpClientLoggingConfigurationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shipped_configuration_limits_http_client_logs_to_warning(bool includeDevelopment)
    {
        var root = FindAppsettingsDirectory();
        var configuration = BuildConfiguration(root, includeDevelopment);
        using var logger = CreateLogger(configuration);

        var httpClientLogger = logger.ForContext(Constants.SourceContextPropertyName,
            "System.Net.Http.HttpClient.IOciArtifactClient.LogicalHandler");
        httpClientLogger.IsEnabled(LogEventLevel.Information).Should().BeFalse();
        httpClientLogger.IsEnabled(LogEventLevel.Warning).Should().BeTrue();
        logger.ForContext(Constants.SourceContextPropertyName, "Reeve.Infrastructure.Discovery.DiscoveryService")
            .IsEnabled(LogEventLevel.Information).Should().BeTrue();
    }

    [Fact]
    public void In_memory_override_re_enables_http_client_information_logs()
    {
        var root = FindAppsettingsDirectory();
        var configuration = BuildConfiguration(root, includeDevelopment: false, addInformationOverride: true);
        using var logger = CreateLogger(configuration);

        logger.ForContext(Constants.SourceContextPropertyName,
                "System.Net.Http.HttpClient.IOciArtifactClient.LogicalHandler")
            .IsEnabled(LogEventLevel.Information).Should().BeTrue();
    }

    private static Logger CreateLogger(IConfiguration configuration) => new LoggerConfiguration()
        .ApplyRootSettings(SerilogSettings.Read(configuration))
        .CreateLogger();

    private static IConfiguration BuildConfiguration(string root, bool includeDevelopment,
        bool addInformationOverride = false)
    {
        var builder = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(root, "appsettings.json"), optional: false);
        if (includeDevelopment)
        {
            builder.AddJsonFile(Path.Combine(root, "appsettings.Development.json"), optional: false);
        }

        if (addInformationOverride)
        {
            builder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Serilog:MinimumLevel:Override:System.Net.Http.HttpClient"] = "Information"
            });
        }

        return builder.Build();
    }

    private static string FindAppsettingsDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "backend", "src", "Reeve.Api");
            if (File.Exists(Path.Combine(candidate, "appsettings.json")))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the shipped Reeve.Api appsettings files.");
    }
}
