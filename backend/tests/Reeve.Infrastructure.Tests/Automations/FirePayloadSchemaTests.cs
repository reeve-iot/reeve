using AwesomeAssertions;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class FirePayloadSchemaTests
{
    private sealed class DeclaresNothingFactory : ITriggerPluginFactory
    {
        public string TriggerTypeId => "DeclaresNothing";
        public string DisplayName => "Declares Nothing";
        public string Description => "A trigger type that reports no fire payload.";
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) =>
            throw new NotSupportedException("Schema-only fixture.");
    }

    [Fact]
    public void A_factory_that_declares_nothing_gets_the_empty_schema_for_free()
    {
        ITriggerPluginFactory factory = new DeclaresNothingFactory();

        factory.FirePayloadSchema.Should().BeEmpty();
    }

    [Fact]
    public void The_reserved_names_are_the_two_the_host_sets_last()
        => TriggerPayloadField.ReservedNames.Should().BeEquivalentTo(new[] { "id", "firedAt" });

    [Fact]
    public void The_contract_and_the_engine_agree_on_which_names_are_reserved()
    {
        TriggerPayloadField.ReservedNames.Should().BeEquivalentTo(TriggerEnvelope.ReservedKeys);
        TriggerPayloadField.ReservedId.Should().Be(TriggerEnvelope.IdKey);
        TriggerPayloadField.ReservedFiredAt.Should().Be(TriggerEnvelope.FiredAtKey);
    }
}
