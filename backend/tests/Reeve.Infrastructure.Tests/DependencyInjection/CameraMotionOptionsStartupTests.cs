using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using StackExchange.Redis;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class CameraMotionOptionsStartupTests
{
    private static ServiceProvider BuildProvider(string? ptzQuietSeconds)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1,connectTimeout=100",
        };
        if (ptzQuietSeconds is not null)
        {
            settings["CameraMotion:PtzQuietSeconds"] = ptzQuietSeconds;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        return services.BuildServiceProvider();
    }

    private static int Resolve(ServiceProvider provider) =>
        provider.GetRequiredService<IOptions<CameraMotionOptions>>().Value.PtzQuietSeconds;

    [Theory]
    [InlineData("-1")]
    [InlineData("121")]
    [InlineData("100000")]
    public async Task A_quiet_window_outside_zero_to_120_seconds_fails_the_start(string seconds)
    {
        using var provider = BuildProvider(seconds);

        var start = () => StartupOptionsValidation.ValidateAsync(provider);

        (await start.Should().ThrowAsync<Exception>()).Where(e => e.ToString().Contains("PtzQuietSeconds"));
        FluentActions.Invoking(() => Resolve(provider)).Should().Throw<OptionsValidationException>().WithMessage("*PtzQuietSeconds*");
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("120", 120)]
    [InlineData(null, 10)]
    public async Task The_ends_of_the_range_and_an_unset_value_are_accepted(string? seconds, int expected)
    {
        using var provider = BuildProvider(seconds);

        Resolve(provider).Should().Be(expected);
        var start = () => StartupOptionsValidation.ValidateAsync(provider);
        await start.Should().NotThrowAsync("nothing else in this configuration is invalid");
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Tests";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public string EnvironmentName { get; set; } = Environments.Production;

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
    }
}
