using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions.Contracts;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class GatewaySettingsKeysTests
{
    private static readonly GatewaySettingsKey Namespace = GatewaySettingsKeys.KubernetesNamespace;

    [Fact]
    public void Resolve_returns_the_open_map_entry()
    {
        Resolve("""{"providers":{"Kubernetes":{"namespace":"home"}}}""", Namespace)
            .GetRawText().Should().Be("""{"namespace":"home"}""");
    }

    [Fact]
    public void A_null_entry_resolves_to_nothing()
    {
        Resolve("""{"providers":{"Kubernetes":null}}""", Namespace)
            .ValueKind.Should().Be(JsonValueKind.Undefined);
    }

    [Theory]
    [InlineData("""{"providers":{"kubernetes":"ws://scalar"}}""", "\"ws://scalar\"")]
    [InlineData("""{"providers":{"kubernetes":["ns"]}}""", "[\"ns\"]")]
    public void An_entry_that_is_not_an_object_resolves_to_itself(
        string json, string expected)
    {
        var resolution = Resolve(json, Namespace);

        resolution.GetRawText().Should().Be(expected);
    }

    [Fact]
    public void The_last_of_two_entries_that_differ_only_in_case_wins()
    {
        var resolution = Resolve(
            """{"providers":{"Kubernetes":{"namespace":"first"},"KUBERNETES":{"namespace":"last"}}}""", Namespace);

        resolution.GetRawText().Should().Be("""{"namespace":"last"}""");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"providers":[]}""")]
    [InlineData("""{"providers":{"manual":null}}""")]
    public void A_row_that_names_no_provider_for_the_key_resolves_to_nothing(string json)
    {
        var resolution = Resolve(json, Namespace);

        resolution.ValueKind.Should().Be(JsonValueKind.Undefined);
    }

    [Fact]
    public void Each_url_key_resolves_the_provider_it_names()
    {
        var row = Json("""
            {"providers":{"docker":{"gatewayUrl":"ws://d"},"kubernetes":{"gatewayUrl":"ws://k"},
             "manual":{"externalGatewayUrl":"wss://m"}}}
            """);

        foreach (var key in GatewaySettingsKeys.Urls)
        {
            var resolution = GatewaySettingsKeys.Resolve(row, key);

            resolution.ValueKind.Should().Be(JsonValueKind.Object, $"key {key.EntryName}");
            GatewaySettingsKeys.Value(row, key).Should().NotBeNull($"key {key.EntryName}");
        }
    }

    [Fact]
    public void A_submitted_blob_carries_a_url_key_however_the_key_is_spelled()
    {
        var settings = Settings(
            (WorkloadProviderId.Parse("docker"), """{"GatewayUrl":null}"""),
            (WorkloadProviderId.Parse("manual"), """{"externalGatewayUrl":"wss://m"}"""));

        GatewaySettingsKeys.CarriesGatewayUrlKey(settings).Should().BeTrue("a JSON null is the key being present");
    }

    [Fact]
    public void A_submitted_blob_whose_entries_carry_no_url_key_is_accepted()
    {
        var settings = Settings(
            (WorkloadProviderId.Parse("docker"), """{"externalGatewayUrl":"wss://not-dockers"}"""),
            (WorkloadProviderId.Parse("manual"), """{"namespace":"not-a-url-key"}"""));

        GatewaySettingsKeys.CarriesGatewayUrlKey(settings).Should().BeFalse();
    }

    [Fact]
    public void A_provider_entry_with_no_provider_id_names_no_provider()
    {
        var settings = Settings((default, """{"gatewayUrl":"ws://docker"}"""));

        GatewaySettingsKeys.CarriesGatewayUrlKey(settings)
            .Should().BeFalse("an id with no value is no provider, and is not a throw either");
    }

    private static WorkloadOrchestratorSettings Settings(
        params (WorkloadProviderId Provider, string Entry)[] entries) => new()
        {
            Providers = entries.ToDictionary(entry => entry.Provider, entry => Json(entry.Entry)),
        };

    private static JsonElement Resolve(string json, GatewaySettingsKey key)
        => GatewaySettingsKeys.Resolve(Json(json), key);

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
