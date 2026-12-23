using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendSiloHostTests
{
    [Fact]
    public async Task A_silo_that_cannot_be_launched_fails_the_start_of_the_host()
    {
        using var host = HostWithoutClusterStore();

        var start = () => host.StartAsync();

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cluster store has no connection string*");
    }

    private static IHost HostWithoutClusterStore()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [ReplicaIdResolver.EnvironmentKey] = "replica-a" });
        var version = Substitute.For<IAppVersionProvider>();
        version.InformationalVersion.Returns("2.0.0");
        builder.Services.AddSingleton(version);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(Substitute.For<IPoolCertificateAuthority>());
        builder.Services.AddBackendSilo(builder.Configuration);
        return builder.Build();
    }
}
