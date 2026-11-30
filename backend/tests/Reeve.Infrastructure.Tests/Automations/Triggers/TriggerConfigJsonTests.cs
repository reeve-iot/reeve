using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class TriggerConfigJsonTests
{
    [Theory]
    [InlineData("""{"value":null}""")]
    [InlineData("""{}""")]
    [InlineData("""{"value":"gt"}""")]
    [InlineData("""{"value":-15}""")]
    [InlineData("""{"value":true}""")]
    public void Admission_reads_each_value_kind_as_the_trigger_runtime_does(string payload) =>
        TriggerConfigJson.Text(TriggerConfigJson.Parse(payload), "value")
            .Should().Be(TriggerSyncRunner.ParseTriggerConfiguration(payload).GetValueOrDefault("value"));
}
