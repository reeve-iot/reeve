using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.HealthAlerts;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;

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
        await using var cluster = await BackendTestCluster.StartAsync(1, new SiloSetup(
            (services, _) =>
            {
                services.AddSingleton(new ReplicaStatusAlertReconciler(
                    Substitute.For<IReplicaRosterReader>(), Substitute.For<IPluginInstanceNames>(), Substitute.For<IAlertRegistry>(),
                    Substitute.For<IOpenAlertReader>(), Substitute.For<IPoolAlertFacts>(), Substitute.For<ISystemClock>(),
                    NullLogger<ReplicaStatusAlertReconciler>.Instance));
                services.AddBackendSiloService<ReplicaStatusAlertReconciler>();
                services.AddSingleton<HealthAlertPass>();
                services.AddBackendSiloService<HealthAlertPass>();
                services.AddSingleton(new HealthAlertCheckRegistration(typeof(HealthAlertsGrainTests)));
                services.AddScoped(_ => this);
            },
            BackendSilo.GrainAssemblies));

        await cluster.Silos[0].Grains.GetGrain<IHealthAlertsGrain>(0).EnsureRunning();

        await ran.Task.WaitAsync(Generous);
    }

    Task IHealthAlertCheck.RunAsync(CancellationToken cancellationToken)
    {
        ran.TrySetResult();
        return Task.CompletedTask;
    }
}
