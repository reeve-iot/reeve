using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ArmedTriggerGrantsRegistrationTests(ReeveApiFactory factory)
{
    [Fact]
    public void The_grant_sweep_reads_the_arms_of_the_runner_the_host_starts()
    {
        var runner = factory.Services.GetRequiredService<TriggerSyncRunner>();

        factory.Services.GetRequiredService<IArmedTriggerGrants>().Should().BeSameAs(runner,
            "the runner the lanes hold the arms on is the one the sweep reads back");

        var reconciler = factory.Services.GetRequiredService(
            Type.GetType("Reeve.Infrastructure.Plugins.PluginGrantReconciler, Reeve.Infrastructure", throwOnError: true)!);

        ArmsTheReconcilerCompares(reconciler).Should().BeSameAs(runner,
            "the sweep must compare the arms of that same runner — comparing another instance's arms would "
            + "re-arm triggers this replica never armed");
    }

    private static IArmedTriggerGrants? ArmsTheReconcilerCompares(object reconciler) =>
        reconciler.GetType()
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Select(field => field.GetValue(reconciler))
            .OfType<IArmedTriggerGrants>()
            .FirstOrDefault();
}
