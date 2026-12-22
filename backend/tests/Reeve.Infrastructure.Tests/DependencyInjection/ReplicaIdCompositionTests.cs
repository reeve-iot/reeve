using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Cluster;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class ReplicaIdCompositionTests
{
    private static ServiceCollection Compose(bool migrateOnly, params (string Key, string? Value)[] ids)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        };
        foreach (var (key, value) in ids) settings[key] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment(), migrateOnly);
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        return services;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_host_without_a_replica_id_is_refused_naming_both_settings(bool migrateOnly)
    {
        var compose = () => Compose(migrateOnly, ("REPLICA_ID", "  "));

        compose.Should().Throw<InvalidOperationException>().WithMessage("*REPLICA_ID*Workflow:Engine:ReplicaId*");
    }

    [Fact]
    public void The_environment_id_is_the_identity_every_membership_shares()
    {
        using var provider = Compose(
            migrateOnly: false, ("REPLICA_ID", "from-env"), ("Workflow:Engine:ReplicaId", "from-workflow")).BuildServiceProvider();

        provider.GetRequiredService<IReplicaIdentity>().ReplicaId.Should().Be("from-env");
    }

    [Fact]
    public void The_workflow_id_serves_when_the_environment_one_is_unset()
    {
        using var provider = Compose(migrateOnly: false, ("Workflow:Engine:ReplicaId", "from-workflow")).BuildServiceProvider();

        provider.GetRequiredService<IReplicaIdentity>().ReplicaId.Should().Be("from-workflow");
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
