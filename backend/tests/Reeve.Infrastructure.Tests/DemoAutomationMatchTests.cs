using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public sealed class DemoAutomationMatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid SetSwitch = Guid.NewGuid();
    private const string Warm = "Turns the fan on when the bedroom gets too warm.";

    [Fact]
    public void A_demo_automation_seeded_before_ids_were_derived_is_claimed_by_its_demo_name_description_and_workflow()
    {
        var seed = Seed("Bedroom too warm", Warm);
        var earlier = Make(Guid.NewGuid(), "Bedroom too warm", Warm, SetSwitch);

        var owned = DemoAutomationMatch.Owned([seed], [earlier]);

        owned.Should().ContainKey(seed.Id).WhoseValue.Should().BeSameAs(earlier);
    }

    [Theory]
    [InlineData("Bedroom too warm", "mine", false)]
    [InlineData("bedroom too warm", Warm, false)]
    [InlineData("Bedroom too warm", Warm, true)]
    public void A_namesake_the_user_wrote_or_bound_elsewhere_is_never_claimed(string name, string description, bool otherWorkflow)
    {
        var seed = Seed("Bedroom too warm", Warm);
        var namesake = Make(Guid.NewGuid(), name, description, otherWorkflow ? Guid.NewGuid() : SetSwitch);

        DemoAutomationMatch.Owned([seed], [namesake]).Should().BeEmpty();
    }

    [Fact]
    public void The_derived_id_wins_over_a_namesake_and_each_row_is_claimed_once()
    {
        var seed = Seed("Bedroom too warm", Warm);
        var derived = Make(seed.Id, "Bedroom too warm", Warm, SetSwitch);
        var namesake = Make(Guid.NewGuid(), "Bedroom too warm", Warm, SetSwitch);

        var owned = DemoAutomationMatch.Owned([seed], [namesake, derived]);

        owned.Should().ContainSingle().Which.Value.Should().BeSameAs(derived);
    }

    private static DemoAutomationSeed Seed(string name, string description) =>
        new(DemoContentIds.Automation(name), name, description, SetSwitch);

    private static Automation Make(Guid id, string name, string description, Guid workflowId) =>
        new(id, name, description, workflowId, null, true, false, Guid.NewGuid(), Now);
}
