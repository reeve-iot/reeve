using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class BuiltInTriggerTypeCatalogueTests
{
    [Fact]
    public void The_catalogue_describes_exactly_what_the_built_in_factories_declare()
    {
        var plugins = new BuiltInAutomationPlugins(
            Substitute.For<IDeviceStateFeed>(),
            Substitute.For<IDeviceEventFeed>(),
            new Lazy<IUserLocationFeed>(() => Substitute.For<IUserLocationFeed>()),
            Substitute.For<IWebhookTriggerService>(),
            Substitute.For<IServiceScopeFactory>(),
            null!,
            NullLoggerFactory.Instance,
            Substitute.For<ISystemClock>(),
            Options.Create(new AutomationFreshnessOptions()),
            Options.Create(new TelemetryIngestOptions()),
            new Lazy<ICooldownGate>(() => Substitute.For<ICooldownGate>()));

        var registered = new TriggerPluginRegistry([], [plugins]).GetAll()
            .Select(factory => new TriggerTypeInfo(
                factory.TriggerTypeId,
                factory.DisplayName,
                factory.Description,
                [.. factory.ConfigurationSchema],
                [.. factory.FirePayloadSchema]));

        BuiltInTriggerTypeCatalogue.All.Should().BeEquivalentTo(registered);
    }

    [Fact]
    public void A_type_is_found_whatever_the_casing_of_its_id()
    {
        BuiltInTriggerTypeCatalogue.Find("statechange")!.Id.Should().Be(BuiltInTriggerTypes.StateChange);
        BuiltInTriggerTypeCatalogue.Find("Unknown").Should().BeNull();
    }
}
