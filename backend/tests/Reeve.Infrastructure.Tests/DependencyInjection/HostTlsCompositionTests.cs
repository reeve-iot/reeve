using System.Net.Http;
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
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class HostTlsCompositionTests
{
    private static ServiceProvider Compose(TestCa? listed)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
        };
        if (listed is not null)
        {
            settings["Tls:TrustedCaCertificates"] = listed.Pem;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddEmptyDatabaseConfigViews();
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<Reeve.Infrastructure.Security.EgressAllowlistProvider>().Install(
            Reeve.Infrastructure.Security.ManagedEgress.Build(new Reeve.Infrastructure.Security.ManagedEgressOptions
            {
                Entries = [new Reeve.Infrastructure.Security.ManagedEgressEntryOptions { Kind = "PrivateHost", Pattern = "localhost" }],
            }));
        return provider;
    }

    private static async Task<bool> ReachesAsync(HttpClient client, LoopbackTlsServer server)
    {
        try
        {
            using var response = await client.GetAsync($"https://localhost:{server.Port}/");
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    [Fact]
    public async Task The_composed_host_gives_its_own_http_clients_and_its_object_storage_client_the_listed_ca()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        await using var listedS3Server = new LoopbackTlsServer(leaf);
        await using var emptyS3Server = new LoopbackTlsServer(leaf);
        await using var listed = Compose(ca);
        await using var empty = Compose(null);

        (await server.ConnectAsync("localhost", listed.GetRequiredService<IHostTlsTrust>().ValidationCallback)).Should().BeTrue();
        (await ReachesAsync(listed.GetRequiredService<IHttpClientFactory>().CreateClient("not-configured-anywhere"), server))
            .Should().BeTrue("the handler filter is registered");
        (await ReachesAsync(new HttpClient(listed.GetRequiredService<SsrfGuard>().CreateGuardedHandler(
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), allowAutoRedirect: false)), server))
            .Should().BeTrue("the guard takes the registered trust");
        (await HostTlsWiringTests.S3ReachesAsync(listed.GetRequiredService<IS3ClientFactory>(), listedS3Server))
            .Should().BeTrue("the object storage client factory takes the registered trust");
        (await HostTlsWiringTests.S3ReachesAsync(empty.GetRequiredService<IS3ClientFactory>(), emptyS3Server))
            .Should().BeFalse("with no list the composed object storage client refuses the same certificate");

        (await ReachesAsync(empty.GetRequiredService<IHttpClientFactory>().CreateClient("not-configured-anywhere"), server))
            .Should().BeFalse("with no list the same client is refused");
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
