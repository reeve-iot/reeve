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

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class RateLimitKeyPrefixStartupTests
{
    private static ServiceProvider BuildProvider(params (string Key, string Value)[] extra)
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
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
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

    private static RateLimitingStorageOptions Resolve(ServiceProvider provider) =>
        provider.GetRequiredService<IOptions<RateLimitingStorageOptions>>().Value;

    [Theory]
    [InlineData("has space")]
    [InlineData("slash/prefix")]
    [InlineData("")]
    public void A_key_prefix_outside_the_allowed_characters_fails_the_options(string prefix)
    {
        using var provider = BuildProvider(("RateLimiting:KeyPrefix", prefix));

        FluentActions.Invoking(() => Resolve(provider)).Should().Throw<OptionsValidationException>()
            .WithMessage("*KeyPrefix*");
    }

    [Theory]
    [InlineData("ratelimit")]
    [InlineData("reeve:rate-limit_1")]
    public void A_key_prefix_inside_the_allowed_characters_passes(string prefix)
    {
        using var provider = BuildProvider(("RateLimiting:KeyPrefix", prefix));

        Resolve(provider).KeyPrefix.Should().Be(prefix);
    }

    [Fact]
    public void A_rate_limiting_key_the_host_does_not_read_is_ignored_at_start()
    {
        using var provider = BuildProvider(("RateLimiting:Unread", "3"));

        FluentActions.Invoking(() => Resolve(provider)).Should().NotThrow();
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
