using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledTriggerFactoryTests
{
    private static readonly PooledPartsOwner Owner = new("pool-fixture", "/plugins/PluginForPool.dll", "1.0.0", PluginManifestPermissions.Empty, PooledPartsRig.NoParts);

    internal static TriggerTypeDescriptor Descriptor(string triggerTypeId = "pool-fixture.described-trigger") => new(
        triggerTypeId,
        "Described trigger",
        "Sets every member the description carries.",
        [
            new PluginConfigField("Host", "Host", PluginConfigFieldType.Text, true, false, "localhost", "Where it listens"),
            new PluginConfigField("Token", "Token", PluginConfigFieldType.Password, true, true, null, null),
            new PluginConfigField("Mode", "Mode", PluginConfigFieldType.Select, false, false, "a", null)
            {
                Options = [new PluginConfigFieldOption("a", "Alpha"), new PluginConfigFieldOption("b", "Beta")],
            },
        ],
        [
            new TriggerPayloadFieldDescriptor("deviceId", "String", "The device that fired."),
            new TriggerPayloadFieldDescriptor("level", "Number", "How strong it was."),
        ]);

    [Fact]
    public void A_pooled_factory_answers_every_member_from_its_descriptor()
    {
        var descriptor = Descriptor();

        var factory = new PooledTriggerFactory(Owner, descriptor, InertTriggerServices.Create());

        factory.Owner.Should().BeSameAs(Owner);
        factory.TriggerTypeId.Should().Be(descriptor.TriggerTypeId);
        factory.DisplayName.Should().Be(descriptor.DisplayName);
        factory.Description.Should().Be(descriptor.Description);
        factory.ConfigurationSchema.Should().Equal(descriptor.ConfigurationSchema);
        factory.ConfigurationSchema.Single(field => field.Name == "Mode").Options.Should().Equal(descriptor.ConfigurationSchema[2].Options!);
        factory.FirePayloadSchema.Select(field => (field.Name, field.Type, field.Description))
            .Should().Equal(descriptor.FirePayloadSchema.Select(field => (field.Name, field.Type, field.Description)));
    }

    [Fact]
    public void The_sensitive_field_names_the_config_protector_reads_come_from_the_description()
    {
        var registry = new TriggerPluginRegistry([], []);
        registry.TryRegisterOwned(Owner.PluginTypeId, new PooledTriggerFactory(Owner, Descriptor(), InertTriggerServices.Create()), out _);
        var protector = new TriggerConfigProtector(
            new EphemeralDataProtectionProvider(), registry, NullLogger<TriggerConfigProtector>.Instance, new KnownSecretRegistry());

        protector.SensitiveFieldNames("pool-fixture.described-trigger").Should().Equal("Token");
    }
}
