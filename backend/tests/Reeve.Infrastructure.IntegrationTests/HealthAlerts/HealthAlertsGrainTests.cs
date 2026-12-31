using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.HealthAlerts;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.HealthAlerts;

[Collection("InfrastructureIntegration")]
public sealed class HealthAlertsGrainTests : IHealthAlertCheck
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly TaskCompletionSource ran = new(TaskCreationOptions.RunContinuationsAsynchronously);

    string IHealthAlertCheck.Name => "Kitchen";

    TimeSpan IHealthAlertCheck.Every => TimeSpan.FromSeconds(30);

    [Fact]
    public async Task The_home_runs_the_registered_checks_once_the_cluster_is_up()
    {
        await using var cluster = await BackendTestCluster.StartAsync(1, services =>
        {
            services.AddSingleton(new ReplicaStatusAlertReconciler(
                Substitute.For<IFleetReports>(), Substitute.For<IPluginInstanceNames>(), Substitute.For<IAlertRegistry>(),
                new FakeConfigView<OpenAlertState>(), Substitute.For<IPoolAlertFacts>(), Substitute.For<ISystemClock>(),
                NullLogger<ReplicaStatusAlertReconciler>.Instance));
            services.AddBackendSiloService<ReplicaStatusAlertReconciler>();
            var clock = Substitute.For<ISystemClock>();
            services.AddSingleton(new SafetySensorAlerts(
                new FakeConfigView<DeviceState>(), new FakeConfigView<OpenAlertState>(), new FakeConfigView<PluginConfig>(),
                IngestViewCaching.Standalone(clock), clock));
            services.AddBackendSiloService<SafetySensorAlerts>();
            services.AddSingleton<HealthAlertPass>();
            services.AddBackendSiloService<HealthAlertPass>();
            services.AddSingleton(new HealthAlertCheckRegistration(typeof(HealthAlertsGrainTests)));
            services.AddScoped(_ => this);
        });

        await cluster.Silos[0].Grains.GetGrain<IHealthAlertsGrain>(0).EnsureRunning();

        await ran.Task.WaitAsync(Generous);
    }

    Task IHealthAlertCheck.RunAsync(CancellationToken cancellationToken)
    {
        ran.TrySetResult();
        return Task.CompletedTask;
    }
}
