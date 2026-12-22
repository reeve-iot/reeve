using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class SigningKeyCompositionTests
{
    private const string Jwt = "Authentication:Jwt:SigningKey";
    private const string OidcState = "Authentication:Oidc:StateSigningKey";

    private static void Compose(bool migrateOnly, params string[] omitted)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            [Jwt] = new string('j', 64),
            [OidcState] = new string('o', 64),
        };
        foreach (var key in omitted) settings.Remove(key);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment(), migrateOnly);
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
    }

    [Theory]
    [InlineData(Jwt)]
    [InlineData(OidcState)]
    public void A_serving_host_refuses_to_compose_without_a_signing_key(string omitted)
    {
        var compose = () => Compose(migrateOnly: false, omitted);
        compose.Should().Throw<InvalidOperationException>().WithMessage($"*{omitted}*must be configured*");
    }

    [Fact]
    public void The_migrate_only_host_composes_without_the_serving_signing_keys()
    {
        var compose = () => Compose(migrateOnly: true, Jwt, OidcState);
        compose.Should().NotThrow("the migration job signs and verifies no token");
    }

    [Fact]
    public void The_migrate_only_host_still_needs_the_bootstrap_password()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
        }).Build();
        var compose = () => new ServiceCollection().AddInfrastructure(configuration, new StubEnvironment(), migrateOnly: true);
        compose.Should().Throw<InvalidOperationException>().WithMessage("*BootstrapAdmin:InitialPassword*");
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
