using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

[Collection(PoolBlockMarksCollection.Name)]
public sealed class PluginTypeDescriberPartsTests
{
    private static PluginTypeDescriptor Describe(string fixture, string pluginTypeId) =>
        new PluginTypeDescriber().Describe(new DescribeTypeRequest(PoolFixtureAssemblies.PathOf(fixture), pluginTypeId));

    [Fact]
    public void Every_trigger_member_and_payload_field_is_described_as_declared()
    {
        var trigger = Describe("PluginForPool", "pool-fixture").Parts.Triggers.Single(candidate => candidate.TriggerTypeId == "pool-fixture.described-trigger");

        trigger.DisplayName.Should().Be("Described trigger");
        trigger.Description.Should().Be("Sets every member the description carries.");
        trigger.ConfigurationSchema.Select(field => (field.Name, field.Type, field.Required, field.Sensitive, field.DefaultValue, field.Description)).Should().Equal(
            ("Host", PluginConfigFieldType.Text, true, false, "localhost", "Where it listens"),
            ("Token", PluginConfigFieldType.Password, true, true, null, null),
            ("Mode", PluginConfigFieldType.Select, false, false, "a", null));
        trigger.ConfigurationSchema[2].Options!.Select(option => (option.Value, option.Label)).Should().Equal(("a", "Alpha"), ("b", "Beta"));
        trigger.FirePayloadSchema.Should().BeEquivalentTo(
            [
                new TriggerPayloadFieldDescriptor("deviceId", "String", "The device that fired."),
                new TriggerPayloadFieldDescriptor("level", "Number", "How strong it was."),
            ],
            options => options.WithStrictOrdering());
    }

    [Fact]
    public void The_subscriber_classes_of_an_assembly_are_listed_by_full_name_and_not_constructed()
    {
        var log = Path.Combine(Path.GetTempPath(), "pool-subscriber-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            using var mark = new EnvironmentMark("POOL_SUBSCRIBER_CONSTRUCTION_LOG", log);

            var subscribers = Describe("PluginForPool", "pool-fixture").Parts.AlertSubscribers;

            subscribers.Select(subscriber => subscriber.TypeName).Should().Contain("PluginForPool.PoolRecordingAlertSubscriber");
            File.Exists(log).Should().BeFalse("describing lists the class and never constructs it");
        }
        finally
        {
            File.Delete(log);
        }
    }

    [Fact]
    public void An_abstract_subscriber_class_is_not_listed()
    {
        var subscribers = Describe("PluginForPool", "pool-fixture").Parts.AlertSubscribers;

        subscribers.Select(subscriber => subscriber.TypeName).Should().NotContain("PluginForPool.PoolAbstractAlertSubscriber");
    }

    [Fact]
    public void An_assembly_without_triggers_or_subscribers_has_empty_lists()
    {
        var parts = Describe("PluginWithBareFactory", "bare-factory").Parts;

        parts.Triggers.Should().BeEmpty();
        parts.AlertSubscribers.Should().BeEmpty();
    }

    [Fact]
    public void A_trigger_registration_that_throws_is_answered_factory_failed_naming_it()
    {
        using var mark = new EnvironmentMark("POOL_TRIGGER_REGISTRATION_MARK");

        var refusal = Assert.Throws<PoolCallException>(() => Describe("PluginForPool", "pool-fixture"));

        refusal.Code.Should().Be(PluginCallCodes.FactoryFailed);
        refusal.Message.Should().Contain("PoolTriggerRegistration").And.Contain("constructing this trigger registration throws");
    }

    [Fact]
    public void A_trigger_registration_whose_factory_listing_throws_is_answered_factory_failed_naming_it()
    {
        using var mark = new EnvironmentMark("POOL_TRIGGER_LISTING_MARK");

        var refusal = Assert.Throws<PoolCallException>(() => Describe("PluginForPool", "pool-fixture"));

        refusal.Code.Should().Be(PluginCallCodes.FactoryFailed);
        refusal.Message.Should().Contain("PoolTriggerRegistration").And.Contain("listing this trigger registration's factories throws");
    }

    [Fact]
    public void A_trigger_factory_whose_metadata_throws_is_answered_factory_failed_naming_it()
    {
        using var mark = new EnvironmentMark("POOL_TRIGGER_METADATA_MARK");

        var refusal = Assert.Throws<PoolCallException>(() => Describe("PluginForPool", "pool-fixture"));

        refusal.Code.Should().Be(PluginCallCodes.FactoryFailed);
        refusal.Message.Should().Contain("PoolFlakyMetadataTriggerFactory").And.Contain("reading this trigger's description throws");
    }

    [Fact]
    public void A_describe_succeeds_again_once_the_trigger_mark_is_gone()
    {
        using (new EnvironmentMark("POOL_TRIGGER_METADATA_MARK"))
        {
            Assert.Throws<PoolCallException>(() => Describe("PluginForPool", "pool-fixture"));
        }

        Describe("PluginForPool", "pool-fixture").Parts.Triggers.Should().NotBeEmpty();
    }
}
