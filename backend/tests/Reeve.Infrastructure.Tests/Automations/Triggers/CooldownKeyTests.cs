using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Triggers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class CooldownKeyTests
{
    private static readonly Guid TriggerA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Camera = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public void The_key_leads_with_the_trigger_id_and_hides_the_rest()
    {
        var key = CooldownKey.ForCameraDetection(TriggerA, Camera, "person", "driveway");

        key.Should().StartWith(TriggerA.ToString("N") + "|",
            "the leading segment is what the degrade-open warning names, and it is not sensitive");
        key.Should().NotContain(Camera.ToString("N"),
            "the rest is hashed — the same posture FireDedupKey takes for its own inputs");
        CooldownKey.TriggerScope(key).Should().Be(TriggerA.ToString("N"));
    }

    [Fact]
    public void The_key_is_a_pure_function_of_the_subject_and_of_nothing_local()
    {
        CooldownKey.ForCameraDetection(TriggerA, Camera, "person", "driveway")
            .Should().Be("11111111111111111111111111111111|sha:DBEA25D7E8CE7546491D84AAC705F508",
                "this value was computed outside the implementation from the trigger id and the hashed "
                + "subject alone; anything that varies per replica or per call would change it");
    }

    [Fact]
    public void Matching_normalises_case_and_whitespace_on_the_subject()
    {
        CooldownKey.ForCameraDetection(TriggerA, Camera, "Person", " driveway ")
            .Should().Be(CooldownKey.ForCameraDetection(TriggerA, Camera, "person", "driveway"),
                "a producer that changes the casing of a label mid-stream must not reset the operator's window");
    }

    [Fact]
    public void An_absent_zone_and_an_empty_zone_are_the_same_subject()
    {
        CooldownKey.ForCameraDetection(TriggerA, Camera, "person", null)
            .Should().Be(CooldownKey.ForCameraDetection(TriggerA, Camera, "person", "   "),
                "a producer that stops sending a zone has not started seeing something new");
    }

    [Fact]
    public void A_key_that_skips_the_grammar_still_reports_a_scope_rather_than_throwing()
    {
        CooldownKey.TriggerScope(null).Should().Be("-");
        CooldownKey.TriggerScope(string.Empty).Should().Be("-");
        CooldownKey.TriggerScope("|leading-separator").Should().Be("|leading-separator",
            "the caller is logging, not branching, so an unparseable key is reported whole");
        CooldownKey.TriggerScope("no-separator-at-all").Should().Be("no-separator-at-all");
    }
}
