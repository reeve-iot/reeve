using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions.Contracts;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.HostSettings;

public sealed class WorkloadSettingsRowsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_document_survives_being_split_into_its_two_rows_and_joined_with_the_pause(bool paused)
    {
        var document = Installation(paused: paused);

        var joined = WorkloadSettingsRows.From(document).ToDocument(paused);

        Same(joined, document).Should().BeTrue();
    }

    [Fact]
    public void The_providers_row_holds_only_the_entries_and_the_selection_row_holds_no_entry()
    {
        var rows = WorkloadSettingsRows.From(Installation());

        var providers = JsonNode.Parse(rows.ProvidersJson)!.AsObject();
        var selection = JsonNode.Parse(rows.SelectionJson)!.AsObject();

        providers.Select(p => p.Key).Should().BeEquivalentTo("docker", "kubernetes");
        selection["provider"]!.GetValue<string>().Should().Be("kubernetes");
        selection.ContainsKey("allowUnpinnedImages").Should().BeFalse("the switch is retired and no longer written");
        selection["mirrors"]!.AsArray().Should().HaveCount(1);
        selection.ContainsKey("providers").Should().BeFalse();
        selection.ContainsKey("reconciliationPaused").Should().BeFalse("the pause is state, kept in the runtime settings");
    }

    [Fact]
    public void The_pause_comes_from_the_state_and_not_from_the_rows()
    {
        var rows = WorkloadSettingsRows.From(Installation(paused: true));

        rows.ToDocument(reconciliationPaused: false).ReconciliationPaused.Should().BeFalse();
        rows.ToDocument(reconciliationPaused: true).ReconciliationPaused.Should().BeTrue();
    }

    [Fact]
    public void An_empty_document_joins_back_to_all_defaults()
    {
        var joined = WorkloadSettingsRows.From(new WorkloadOrchestratorSettings()).ToDocument(false);

        Same(joined, new WorkloadOrchestratorSettings()).Should().BeTrue();
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void A_selection_row_that_still_holds_the_retired_switch_loads_as_if_it_were_absent(string stored)
    {
        var rows = new WorkloadSettingsRows("{}", $$"""{"provider":"manual","allowUnpinnedImages":{{stored}},"mirrors":[]}""", null);

        var joined = rows.ToDocument(false);

        joined.Provider.Should().Be(Reeve.Workloads.Providers.Manual.ManualProvider.Id);
        Same(joined, WorkloadSettingsDefaults.Initial() with { Provider = Reeve.Workloads.Providers.Manual.ManualProvider.Id }).Should().BeTrue();
        WorkloadSettingsRows.From(joined).SelectionJson.Should().NotContain("allowUnpinnedImages");
    }
}
