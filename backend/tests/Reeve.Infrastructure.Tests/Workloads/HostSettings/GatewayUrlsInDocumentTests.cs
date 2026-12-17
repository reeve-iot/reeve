using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.HostSettings;

public sealed class GatewayUrlsInDocumentTests
{
    private const string WithUrls =
        """
        {"providers":{
          "docker":{"gatewayUrl":"ws://docker","networkName":"net"},
          "kubernetes":{"gatewayUrl":"ws://kubernetes","namespace":"home"},
          "manual":{"externalGatewayUrl":"ws://manual"}}}
        """;

    [Fact]
    public void The_urls_and_the_kubernetes_namespace_are_read_from_the_entries()
    {
        var row = GatewayUrlsInDocument.Read(Doc(WithUrls));

        row.Should().Be(new GatewaySettingsRow("ws://docker", "ws://kubernetes", "home", "ws://manual"));
    }

    [Fact]
    public void A_document_without_entries_has_no_url()
    {
        GatewayUrlsInDocument.Read(new WorkloadOrchestratorSettings()).Should().Be(GatewaySettingsRow.Empty);
    }

    [Fact]
    public void Stripping_removes_the_three_keys_and_keeps_every_other_key_and_entry()
    {
        var stripped = GatewayUrlsInDocument.Strip(Doc(WithUrls));

        GatewayUrlsInDocument.Read(stripped).Should().Be(new GatewaySettingsRow(null, null, "home", null));
        Entry(stripped, DockerProvider.Id)["networkName"]!.GetValue<string>().Should().Be("net");
        Entry(stripped, ManualProvider.Id).Should().BeEmpty("the entry stays, only its URL key goes");
    }

    [Fact]
    public void Setting_the_urls_writes_each_into_its_entry_and_creates_an_entry_that_is_missing()
    {
        var document = Doc("""{"providers":{"docker":{"networkName":"net"}}}""");

        var set = GatewayUrlsInDocument.With(document, new GatewaySettingsRow("ws://d", "ws://k", null, "ws://m"));

        GatewayUrlsInDocument.Read(set).Should().Be(new GatewaySettingsRow("ws://d", "ws://k", null, "ws://m"));
        Entry(set, DockerProvider.Id)["networkName"]!.GetValue<string>().Should().Be("net");
    }

    [Fact]
    public void Clearing_a_url_removes_its_key_and_drops_an_entry_it_leaves_empty_but_keeps_the_others()
    {
        var cleared = GatewayUrlsInDocument.With(Doc(WithUrls), new GatewaySettingsRow(null, null, null, null));

        GatewayUrlsInDocument.Read(cleared).Should().Be(new GatewaySettingsRow(null, null, "home", null));
        cleared.Providers.Keys.Should().BeEquivalentTo([DockerProvider.Id, KubernetesProvider.Id], "the manual entry held nothing else");
        Entry(cleared, DockerProvider.Id)["networkName"]!.GetValue<string>().Should().Be("net");
    }

    [Fact]
    public void An_entry_the_operator_saved_empty_is_not_dropped_when_no_url_was_cleared()
    {
        var document = Doc("""{"providers":{"docker":{}}}""");

        var result = GatewayUrlsInDocument.With(document, GatewaySettingsRow.Empty);

        result.Providers.Keys.Should().Contain(DockerProvider.Id);
    }

    [Fact]
    public void A_submission_takes_the_urls_of_the_stored_document_and_keeps_its_own_fields()
    {
        var submitted = Doc("""{"provider":"manual","providers":{"docker":{"networkName":"new-net"}},"allowUnpinnedImages":true}""");

        var carried = GatewayUrlsInDocument.Carry(submitted, Doc(WithUrls));

        GatewayUrlsInDocument.Read(carried).Should().Be(new GatewaySettingsRow("ws://docker", "ws://kubernetes", null, "ws://manual"));
        Entry(carried, DockerProvider.Id)["networkName"]!.GetValue<string>().Should().Be("new-net");
        carried.Provider.Should().Be(ManualProvider.Id);
        carried.AllowUnpinnedImages.Should().BeTrue();
    }

    [Fact]
    public void A_submission_cannot_overwrite_a_stored_url_even_when_it_carries_one()
    {
        var submitted = Doc("""{"providers":{"docker":{"gatewayUrl":"ws://sneaked"}}}""");

        var carried = GatewayUrlsInDocument.Carry(submitted, Doc(WithUrls));

        GatewayUrlsInDocument.Read(carried).DockerGatewayUrl.Should().Be("ws://docker");
    }

    [Fact]
    public void A_document_of_urls_alone_holds_only_urls()
    {
        var urls = GatewayUrlsInDocument.With(WorkloadSettingsDefaults.Initial(), new GatewaySettingsRow("ws://d", "ws://k", null, "ws://m"));

        GatewayUrlsInDocument.HoldsOnlyUrls(urls).Should().BeTrue();
        GatewayUrlsInDocument.HoldsOnlyUrls(WorkloadSettingsDefaults.Initial()).Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"provider":"manual"}""")]
    [InlineData("""{"providers":{"docker":{"networkName":"net","gatewayUrl":"ws://d"}}}""")]
    [InlineData("""{"allowUnpinnedImages":false}""")]
    [InlineData("""{"reconciliationPaused":true}""")]
    [InlineData("""{"mirrors":[{"matchRegistry":"a","mirrorRegistry":"b"}]}""")]
    public void A_document_with_any_other_setting_holds_more_than_urls(string json)
    {
        GatewayUrlsInDocument.HoldsOnlyUrls(Doc(json)).Should().BeFalse();
    }

    [Fact]
    public void A_url_goes_into_the_entry_that_is_already_there_whatever_its_casing_in_the_document()
    {
        var document = Doc("""{"providers":{"Docker":{"networkName":"net"}}}""");

        var result = GatewayUrlsInDocument.With(document, new GatewaySettingsRow("ws://d", null, null, null));

        result.Providers.Should().ContainSingle();
        GatewayUrlsInDocument.Read(result).DockerGatewayUrl.Should().Be("ws://d");
    }

    [Fact]
    public void Setting_a_url_replaces_every_spelling_of_its_key()
    {
        var document = Doc("""{"providers":{"docker":{"gatewayUrl":"ws://old","GATEWAYURL":"ws://older"}}}""");

        var result = GatewayUrlsInDocument.With(document, new GatewaySettingsRow("ws://new", null, null, null));

        var entry = Entry(result, DockerProvider.Id);
        entry.Select(property => property.Key).Should().ContainSingle().Which.Should().Be("gatewayUrl");
        entry["gatewayUrl"]!.GetValue<string>().Should().Be("ws://new");
    }

    [Fact]
    public void Clearing_a_url_held_under_several_spellings_removes_the_emptied_entry()
    {
        var document = Doc("""{"providers":{"docker":{"gatewayUrl":"ws://old","GATEWAYURL":"ws://older"}}}""");

        var result = GatewayUrlsInDocument.With(document, GatewaySettingsRow.Empty);

        result.Providers.Should().BeEmpty();
    }
}
