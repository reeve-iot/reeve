using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class PluginArtifactStoreRegistrationTests
{
    private const string ArtifactNamespace = "core:plugin-artifacts";

    private const string Digest = "fd72d30440b0bae1b1c6db6c8ad807f238ef3ca613aa7e8d5329e1e8ddf7da72";

    private static readonly byte[] Artifact = [0x1f, 0x8b, 0x08, 0x00];

    private static IObjectStorage AcceptingStorage()
    {
        var storage = Substitute.For<IObjectStorage>();
        storage.Limits.Returns(new ObjectStorageLimits(1024));
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new ObjectMetadata(call.Arg<string>(), Artifact.LongLength, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        return storage;
    }

    private static ServiceCollection Registered()
    {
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
        return services;
    }

    [Fact]
    public void The_artifact_store_and_its_namespace_are_registered_scoped()
    {
        var services = Registered();

        services.Should().ContainSingle(d =>
                d.ServiceType == typeof(IPluginArtifactStore) && d.Lifetime == ServiceLifetime.Scoped,
            "the install path, the boot self-heal and uninstall all resolve it per scope");

        services.Should().ContainSingle(d =>
                d.ServiceType == typeof(IObjectStorage)
                && d.IsKeyedService
                && Equals(d.ServiceKey, ArtifactNamespace)
                && d.Lifetime == ServiceLifetime.Scoped,
            "the namespace follows the shape core:discovery is injected with");
    }

    [Fact]
    public async Task The_registered_store_is_handed_the_plugin_artifacts_namespace()
    {
        var services = Registered();

        var storage = AcceptingStorage();
        var provider = Substitute.For<IObjectStorageProvider>();
        provider.ForCore(Arg.Any<string>()).Returns(storage);
        services.RemoveAll<IObjectStorageProvider>();
        services.AddScoped(_ => provider);

        await using var built = services.BuildServiceProvider();
        using var scope = built.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IPluginArtifactStore>();

        await store.PutAsync(Digest, Artifact, CancellationToken.None);

        provider.Received().ForCore("plugin-artifacts");
        provider.DidNotReceive().ForPluginType(Arg.Any<string>());
    }

    [Fact]
    public async Task The_registered_store_reaches_storage_through_a_scope_that_is_not_the_callers()
    {
        var services = Registered();
        var storage = AcceptingStorage();
        var scopesThatServedTheStore = new List<ScopeIdentity>();
        services.RemoveAll<IObjectStorageProvider>();
        services.AddScoped<ScopeIdentity>();
        services.AddScoped<IObjectStorageProvider>(sp => new ScopeReportingProvider(
            sp.GetRequiredService<ScopeIdentity>(), storage, scopesThatServedTheStore));

        await using var built = services.BuildServiceProvider();
        using var callerScope = built.CreateScope();
        var callersScope = callerScope.ServiceProvider.GetRequiredService<ScopeIdentity>();
        var store = callerScope.ServiceProvider.GetRequiredService<IPluginArtifactStore>();

        await store.PutAsync(Digest, Artifact, CancellationToken.None);

        scopesThatServedTheStore.Should().NotBeEmpty("the put has to have gone through the provider at all");
        scopesThatServedTheStore.Should().NotContain(callersScope,
            "a backend from the caller's scope shares the caller's unit of work and commits it");
    }

    private sealed class ScopeIdentity
    {
    }

    private sealed class ScopeReportingProvider(ScopeIdentity scope, IObjectStorage storage, List<ScopeIdentity> asked)
        : IObjectStorageProvider
    {
        public IObjectStorage ForPluginType(string pluginTypeId)
        {
            asked.Add(scope);
            return storage;
        }

        public IObjectStorage ForCore(string subsystem)
        {
            asked.Add(scope);
            return storage;
        }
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
