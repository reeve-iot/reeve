using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class PluginRegistryBootVersionWiringTests
{
    [Fact]
    public void The_composition_root_seeds_factory_and_registration_only_versions_from_the_boot_ledger()
    {
        var ledger = new NativeBootLedger();
        ledger.RecordFactory("acme.factory", "3.0.0");
        ledger.RecordNoFactory("acme.registration", "4.0.0");
        var factory = SubstituteFactory("acme.factory");
        var loaded = new NativePluginBoot(
            new Dictionary<string, IPluginFactory> { ["acme.factory"] = factory }, new DiscoveryMatcherIndex([]), new HashSet<string> { "acme.registration" }, [], []);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.RemoveAll<NativeBootLedger>();
        services.AddSingleton(ledger);
        services.RemoveAll<NativePluginBoot>();
        services.AddSingleton(loaded);

        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<PluginRegistry>();

        registry.FindRegistered("acme.factory")?.Version.Should().Be("3.0.0");
        registry.IsInstanceless("acme.registration", "4.0.0").Should().BeTrue();
    }

    private static IPluginFactory SubstituteFactory(string id)
    {
        var factory = NSubstitute.Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(id);
        return factory;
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
