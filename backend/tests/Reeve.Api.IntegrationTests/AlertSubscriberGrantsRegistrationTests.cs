using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AlertSubscriberGrantsRegistrationTests(ReeveApiFactory factory)
{
    [Fact]
    public void The_grant_sweep_rebuilds_the_subscribers_the_bus_delivers_to()
    {
        var bus = factory.Services.GetRequiredService<ISystemAlertBus>();

        factory.Services.GetRequiredService<IAlertSubscriberGrants>().Should().BeSameAs(bus,
            "the bus that holds the subscribers is the one the sweep reads back");

        var reconciler = factory.Services.GetRequiredService(
            Type.GetType("Reeve.Infrastructure.Plugins.PluginGrantReconciler, Reeve.Infrastructure", throwOnError: true)!);

        SubscribersTheReconcilerRebuilds(reconciler).Should().BeSameAs(bus,
            "the sweep must rebuild the subscribers that same bus delivers to — rebuilding another instance's "
            + "would leave this replica delivering on the old grant");
    }

    private static IAlertSubscriberGrants? SubscribersTheReconcilerRebuilds(object reconciler) =>
        reconciler.GetType()
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Select(field => field.GetValue(reconciler))
            .OfType<IAlertSubscriberGrants>()
            .FirstOrDefault();
}
