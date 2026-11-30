using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Core;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Gateway;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadGatewaySettingsReaderTests
{
    private static readonly WorkloadProviderId[] Providers =
        [DockerProvider.Id, KubernetesProvider.Id, ManualProvider.Id, WorkloadProviderId.Parse("nomad")];

    private static readonly GatewaySettingsRow Stored = new("ws://docker", "ws://kubernetes", null, "ws://manual");

    public static TheoryData<string> OptionSets()
    {
        var data = new TheoryData<string>();
        foreach (var optionSet in GatewaySettingsRowData.OptionSets)
        {
            data.Add(optionSet);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(OptionSets))]
    public async Task With_the_urls_stored_in_the_host_rows_every_provider_gets_its_recorded_base_url(string optionSet)
    {
        await using var db = await TestDbContextFactory.CreateAsync("gateway_reader_parity");
        var harness = new HostSettingsHarness(db);
        await Seed(harness);
        var source = SourceOver(db, harness);
        await source.RefreshAsync();

        var read = await new WorkloadGatewaySettingsReader(source).ReadAsync();

        read.DockerGatewayUrl.Should().Be(Stored.DockerGatewayUrl);
        read.KubernetesGatewayUrl.Should().Be(Stored.KubernetesGatewayUrl);
        read.ManualExternalGatewayUrl.Should().Be(Stored.ManualExternalGatewayUrl);
        var builder = Builder(optionSet);
        foreach (var provider in Providers)
        {
            builder.BaseUrlFor(provider, read).Should().Be(builder.BaseUrlFor(provider, Stored with { KubernetesNamespace = read.KubernetesNamespace }));
        }
    }

    [Fact]
    public async Task With_nothing_saved_the_reader_answers_no_url()
    {
        await using var db = await TestDbContextFactory.CreateAsync("gateway_reader_unseeded");
        var source = SourceOver(db, new HostSettingsHarness(db));
        await source.RefreshAsync();

        var read = await new WorkloadGatewaySettingsReader(source).ReadAsync();

        read.DockerGatewayUrl.Should().BeNull();
        read.KubernetesGatewayUrl.Should().BeNull();
        read.ManualExternalGatewayUrl.Should().BeNull();
    }

    [Fact]
    public async Task The_namespace_is_the_one_in_the_kubernetes_entry()
    {
        await using var db = await TestDbContextFactory.CreateAsync("gateway_reader_namespace");
        var harness = new HostSettingsHarness(db);
        await Seed(harness);
        var source = SourceOver(db, harness);
        await source.RefreshAsync();

        (await new WorkloadGatewaySettingsReader(source).ReadAsync()).KubernetesNamespace.Should().Be("reeve");
    }

    [Fact]
    public async Task A_row_committed_by_another_context_is_seen_after_a_refresh_and_not_before()
    {
        await using var db = await TestDbContextFactory.CreateAsync("gateway_reader_committed");
        var harness = new HostSettingsHarness(db);
        await Seed(harness);
        var source = SourceOver(db, harness);
        await source.RefreshAsync();
        var reader = new WorkloadGatewaySettingsReader(source);
        await using (var other = await TestDbContextFactory.CreateAsync("gateway_reader_committed", ensureFresh: false))
        {
            await new HostSettingsHarness(other).GatewayWriter().ReplaceAsync(Stored with { DockerGatewayUrl = "ws://committed" }, default);
        }

        (await reader.ReadAsync()).DockerGatewayUrl.Should().Be(Stored.DockerGatewayUrl);
        await source.RefreshAsync();
        (await reader.ReadAsync()).DockerGatewayUrl.Should().Be("ws://committed");
    }

    private static async Task Seed(HostSettingsHarness harness)
    {
        await harness.OrchestratorWriter().UpdateAsync(HostSettingsHarness.Installation(), default);
        await harness.GatewayWriter().ReplaceAsync(Stored, default);
    }

    private static DatabaseWorkloadSettingsSource SourceOver(ReeveDbContext db, HostSettingsHarness harness)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => db);
        services.AddScoped<IWorkloadSettingsStore>(_ => harness.Store);
        return new DatabaseWorkloadSettingsSource(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
    }

    private static GatewayBaseUrlBuilder Builder(string optionSet) => new(
        Options.Create(Bind(new ConfigurationBuilder().AddInMemoryCollection(optionSet
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(kv => $"{GatewayEndpointOptions.SectionName}:{kv[0]}", kv => (string?)kv[1]))
            .Build())),
        () => null);

    private static GatewayEndpointOptions Bind(IConfiguration configuration)
    {
        var options = new GatewayEndpointOptions();
        configuration.GetSection(GatewayEndpointOptions.SectionName).Bind(options);
        return options;
    }
}
