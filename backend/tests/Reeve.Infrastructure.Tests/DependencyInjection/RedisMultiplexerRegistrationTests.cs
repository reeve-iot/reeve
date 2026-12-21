using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.DependencyInjection;
using StackExchange.Redis;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class RedisMultiplexerRegistrationTests
{
    private const string UnreachableEndpoint = "127.0.0.1:1,connectTimeout=250";

    private static ServiceCollection Registered(string? redisConnectionString = UnreachableEndpoint)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        };
        if (redisConnectionString is not null)
        {
            settings["Redis:ConnectionString"] = redisConnectionString;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        return services;
    }

    [Fact]
    public void The_multiplexer_is_registered_unconditionally_as_a_singleton()
    {
        Registered().Should().ContainSingle(d =>
            d.ServiceType == typeof(IConnectionMultiplexer) && d.Lifetime == ServiceLifetime.Singleton,
            "every Redis-backed collaborator resolves it with GetRequiredService");
    }

    [Fact]
    public async Task Resolving_it_against_an_unreachable_broker_throws_instead_of_degrading()
    {
        await using var provider = Registered().BuildServiceProvider();

        var resolve = () => provider.GetRequiredService<IConnectionMultiplexer>();

        resolve.Should().Throw<RedisConnectionException>(
            "a Redis-less deployment must fail loudly at boot rather than run with coordination disabled");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Resolving_it_without_a_connection_string_names_the_missing_key(string? connectionString)
    {
        await using var provider = Registered(connectionString).BuildServiceProvider();

        var resolve = () => provider.GetRequiredService<IConnectionMultiplexer>();

        resolve.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain("Redis:ConnectionString");
    }

    [Fact]
    public async Task Host_start_validation_refuses_a_missing_connection_string_by_its_key()
    {
        await using var provider = Registered(redisConnectionString: null).BuildServiceProvider();

        var validate = () => StartupOptionsValidation.ValidateAsync(provider);

        (await validate.Should().ThrowAsync<Exception>())
            .Where(e => e.ToString().Contains("Redis:ConnectionString"));
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
    }
}
