using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.Versioning;
using Reeve.Application.Workflows;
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
        using var host = HostWithoutClusterStore(safeMode: false);

        var start = () => host.StartAsync();

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cluster store has no connection string*");
    }

    [Fact]
    public async Task In_safe_mode_the_host_starts_without_a_silo_and_the_replica_lists_only_itself()
    {
        using var host = HostWithoutClusterStore(safeMode: true);

        await host.StartAsync();

        var grains = () => host.Services.GetRequiredService<IBackendCluster>().Grains;
        grains.Should().Throw<WorkflowHostStartingException>();
        var replicas = host.Services.GetRequiredService<IBackendReplicas>();
        replicas.Active.Should().Equal(replicas.Self);
        (replicas.Self.ReplicaId, replicas.Self.Build).Should().Be(("replica-a", "2.0.0"));
        await host.StopAsync();
    }

    private static IHost HostWithoutClusterStore(bool safeMode)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [ReplicaIdResolver.EnvironmentKey] = "replica-a" });
        var version = Substitute.For<IAppVersionProvider>();
        version.InformationalVersion.Returns("2.0.0");
        builder.Services.AddSingleton(version);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(Substitute.For<IPoolCertificateAuthority>());
        builder.Services.AddSingleton<ISafeModeState>(new SafeModeState(safeMode, null));
        builder.Services.AddBackendSilo(builder.Configuration);
        return builder.Build();
    }
}
