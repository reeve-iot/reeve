using AwesomeAssertions;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class FirePayloadSchemaTests
{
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
