using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Core;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkloadGatewayResourceApiTests(ReeveApiFactory factory)
{
    private const string GatewayEndpoint = "api/integrations/workload-orchestrator/gateway";
    private const string SettingsEndpoint = "api/integrations/workload-orchestrator";

    [Fact]
    public async Task The_gateway_get_is_gated_on_integrations_manage()
    {
        var client = factory.CreateClient();
        await factory.ResetDatabaseAsync();

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.IntegrationsManage);
        try
        {
            (await client.GetAsync(GatewayEndpoint)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            TestAuthHandler.ExcludedPermissions.Remove(PermissionCodes.IntegrationsManage);
        }

        (await client.GetAsync(GatewayEndpoint)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("providers/docker", """{"gatewayUrl":"ws://gateway"}""")]
    [InlineData("selection", """{"provider":null}""")]
    [InlineData("reconciliation-paused", """{"paused":true}""")]
    public async Task The_settings_writes_are_gated_on_workloads_approve(string route, string body)
    {
        var client = factory.CreateClient();
        await factory.ResetDatabaseAsync();

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkloadsApprove);
        try
        {
            var refused = await client.PutAsync($"{SettingsEndpoint}/{route}", Json(body));

            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await WorkloadSettingsSql.ReadRowsAsync(factory)).Should().BeNull("a refused write stores nothing");
        }
        finally
        {
            TestAuthHandler.ExcludedPermissions.Remove(PermissionCodes.WorkloadsApprove);
        }

        (await client.PutAsync($"{SettingsEndpoint}/{route}", Json(body))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_provider_entries_save_the_gateway_urls_into_the_settings_rows()
    {
        var client = factory.CreateClient();
        await factory.ResetDatabaseAsync();

        (await WorkloadSettingsSql.ReadRowsAsync(factory)).Should().BeNull("the reset leaves no settings rows");
        JsonNode.Parse(await client.GetStringAsync(GatewayEndpoint))!["dockerGatewayUrl"].Should().BeNull();

        (await PutAsync(client, "providers/docker", """{"gatewayUrl":"ws://docker"}""")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAsync(client, "providers/kubernetes", """{"gatewayUrl":"ws://kubernetes"}""")).StatusCode.Should().Be(HttpStatusCode.OK);
        var manual = await PutAsync(client, "providers/manual", """{"externalGatewayUrl":"ws://manual"}""");

        manual.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonNode.Parse(await manual.Content.ReadAsStringAsync())!;
        body["workloadProviders"]!["providers"]!["docker"]!["gatewayUrl"]!.GetValue<string>().Should().Be("ws://docker");
        body["workloadProviders"]!["providers"]!["kubernetes"]!["gatewayUrl"]!.GetValue<string>().Should().Be("ws://kubernetes");
        body["workloadProviders"]!["providers"]!["manual"]!["externalGatewayUrl"]!.GetValue<string>().Should().Be("ws://manual");

        (await WorkloadSettingsSql.ReadRowsAsync(factory)).Should()
            .Contain("ws://docker").And.Contain("ws://kubernetes").And.Contain("ws://manual");
        var gateway = JsonNode.Parse(await client.GetStringAsync(GatewayEndpoint))!;
        gateway["dockerGatewayUrl"]!.GetValue<string>().Should().Be("ws://docker");
    }

    [Fact]
    public async Task A_provider_entry_put_replaces_that_entry_only()
    {
        var client = factory.CreateClient();
        await factory.ResetDatabaseAsync();
        (await PutAsync(client, "providers/docker", """{"networkName":"reeve","gatewayUrl":"ws://first"}""")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAsync(client, "providers/manual", """{"externalGatewayUrl":"ws://manual"}""")).StatusCode.Should().Be(HttpStatusCode.OK);

        var second = await PutAsync(client, "providers/docker", """{"networkName":"reeve","gatewayUrl":"ws://second"}""");

        second.StatusCode.Should().Be(HttpStatusCode.OK);
        (await WorkloadSettingsSql.ReadRowsAsync(factory)).Should()
            .Contain("ws://second").And.Contain("ws://manual").And.NotContain("ws://first");
        (await SettingsUrlAsync(client, "docker", "gatewayUrl")).Should().Be("ws://second");
    }

    [Theory]
    [InlineData("""{"settings":{"provider":"manual","providers":{"manual":{"externalGatewayUrl":"ws://stale"}},"reconciliationPaused":false}}""")]
    [InlineData("""{"SETTINGS":{"PROVIDERS":{"KUBERNETES":{"GATEWAYURL":"ws://gw"}},"RECONCILIATIONPAUSED":false}}""")]
    [InlineData("""{"settings":{}}""")]
    public async Task A_whole_document_put_is_not_an_allowed_method_and_changes_nothing(string body)
    {
        var client = factory.CreateClient();
        await factory.ResetDatabaseAsync();
        (await PutAsync(client, "reconciliation-paused", """{"paused":true}""")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAsync(client, "providers/docker", """{"gatewayUrl":"ws://docker"}""")).StatusCode.Should().Be(HttpStatusCode.OK);

        var rowsBefore = await WorkloadSettingsSql.ReadRowsAsync(factory);
        (await SettingsPausedAsync(client)).Should().BeTrue();

        var refused = await client.PutAsync(SettingsEndpoint, Json(body));

        refused.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await WorkloadSettingsSql.ReadRowsAsync(factory)).Should().Be(rowsBefore);
        (await SettingsPausedAsync(client)).Should().BeTrue();
    }

    [Fact]
    public async Task The_gateway_put_is_not_an_allowed_method_and_changes_nothing()
    {
        var client = factory.CreateClient();
        await factory.ResetDatabaseAsync();
        (await PutAsync(client, "providers/docker", """{"gatewayUrl":"ws://docker"}""")).StatusCode.Should().Be(HttpStatusCode.OK);
        var rowsBefore = await WorkloadSettingsSql.ReadRowsAsync(factory);

        var refused = await client.PutAsync(GatewayEndpoint, Json("""{"dockerGatewayUrl":"ws://other"}"""));

        refused.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await WorkloadSettingsSql.ReadRowsAsync(factory)).Should().Be(rowsBefore);
    }

    [Fact]
    public async Task A_fault_after_the_rows_are_saved_rolls_every_row_back()
    {
        var client = factory.CreateClient();
        await factory.ResetDatabaseAsync();
        (await PutAsync(client, "selection", """{"provider":"manual"}""")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAsync(client, "providers/docker", """{"gatewayUrl":"ws://docker"}""")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAsync(client, "providers/manual", """{"externalGatewayUrl":"ws://manual"}""")).StatusCode.Should().Be(HttpStatusCode.OK);

        var rowsBefore = await WorkloadSettingsSql.ReadRowsAsync(factory);
        (await SettingsPausedAsync(client)).Should().BeFalse();

        await using var faulty = FaultyGatewayHosts.WithSaveThatFaultsAfterWriting(
            factory, () => new InvalidOperationException("Injected: the save faulted after it wrote."));
        using var faultyClient = faulty.CreateClient();
        (await SettingsPausedAsync(faultyClient)).Should().BeFalse();

        var response = await PutAsync(faultyClient, "reconciliation-paused", """{"paused":true}""");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await WorkloadSettingsSql.ReadRowsAsync(factory)).Should().Be(rowsBefore);
        (await SettingsPausedAsync(client)).Should().BeFalse("the rolled-back save reached no replica");
        (await SettingsPausedAsync(faultyClient)).Should().BeFalse(
            "the faulting host's own cache must not keep serving the rolled-back blob");
    }

    [Fact]
    public async Task A_blocked_provider_switch_is_refused_with_409_and_saves_nothing()
    {
        var client = factory.CreateClient();
        await factory.ResetDatabaseAsync();
        (await PutAsync(client, "selection", """{"provider":"manual"}""")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAsync(client, "providers/docker", """{"gatewayUrl":"ws://docker"}""")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAsync(client, "providers/manual", """{"externalGatewayUrl":"ws://manual"}""")).StatusCode.Should().Be(HttpStatusCode.OK);

        var rowsBefore = await WorkloadSettingsSql.ReadRowsAsync(factory);

        await using var blocked = FaultyGatewayHosts.WithJudgeThatBlocksTheSwitch(factory);
        using var blockedClient = blocked.CreateClient();
        (await SettingsPausedAsync(blockedClient)).Should().BeFalse();

        var response = await PutAsync(blockedClient, "selection", """{"provider":"docker"}""");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["code"]!.GetValue<string>().Should().Be("provider_switch_blocked");
        (await WorkloadSettingsSql.ReadRowsAsync(factory)).Should().Be(rowsBefore);
        (await SettingsPausedAsync(blockedClient)).Should().BeFalse(
            "the refused save's own host must not serve the blob its update cached");
    }

    [Fact]
    public async Task The_pause_is_saved_while_every_judged_write_is_refused()
    {
        var client = factory.CreateClient();
        await factory.ResetDatabaseAsync();

        await using var blocked = FaultyGatewayHosts.WithJudgeThatBlocksTheSwitch(factory);
        using var blockedClient = blocked.CreateClient();

        (await PutAsync(blockedClient, "selection", """{"provider":"docker"}""")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var paused = await PutAsync(blockedClient, "reconciliation-paused", """{"paused":true}""");

        paused.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await paused.Content.ReadAsStringAsync())!["reconciliationPaused"]!.GetValue<bool>().Should().BeTrue();
        (await SettingsPausedAsync(client)).Should().BeTrue();
    }

    internal static Task<HttpResponseMessage> PutAsync(HttpClient client, string route, string body) =>
        client.PutAsync($"{SettingsEndpoint}/{route}", Json(body));

    internal static async Task<string?> SettingsUrlAsync(HttpClient client, string provider, string key)
    {
        var body = JsonNode.Parse(await client.GetStringAsync(SettingsEndpoint));
        return body?["workloadProviders"]?["providers"]?[provider]?[key]?.GetValue<string>();
    }

    internal static async Task<bool?> SettingsPausedAsync(HttpClient client)
    {
        var body = JsonNode.Parse(await client.GetStringAsync(SettingsEndpoint));
        return body?["reconciliationPaused"]?.GetValue<bool>();
    }

    internal static async Task<bool?> WaitForSettingsPausedAsync(HttpClient client, bool expected, TimeSpan within)
    {
        var deadline = DateTimeOffset.UtcNow + within;
        bool? seen = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            seen = await SettingsPausedAsync(client);
            if (seen == expected)
            {
                return seen;
            }

            await Task.Delay(100);
        }

        return seen;
    }

    internal static async Task<string?> WaitForSettingsUrlAsync(
        HttpClient client, string provider, string key, string? expected, TimeSpan within)
    {
        var deadline = DateTimeOffset.UtcNow + within;
        string? seen = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            seen = await SettingsUrlAsync(client, provider, key);
            if (seen == expected)
            {
                return seen;
            }

            await Task.Delay(100);
        }

        return seen;
    }

    internal static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    internal static JsonElement Parse(string rowJson)
    {
        using var document = JsonDocument.Parse(rowJson);
        return document.RootElement.Clone();
    }

    internal static void ShouldBeTheRow(string actual, string expected) =>
        JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected))
            .Should().BeTrue($"the row should be {expected} but it was {actual}");
}

internal static class WorkloadSettingsSql
{
    internal static async Task<string?> ReadRowsAsync(ReeveApiFactory factory)
    {
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("PrimaryDatabase"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT string_agg(feature || ' ' || document::text, E'\n' ORDER BY feature) FROM integration.workload_settings",
            connection);
        return await command.ExecuteScalarAsync() as string;
    }
}

internal static class FaultyGatewayHosts
{
    internal static WebApplicationFactory<Program> WithSaveThatFaultsAfterWriting(
        WebApplicationFactory<Program> factory, Func<Exception> fault) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var registered = services.Last(descriptor => descriptor.ServiceType == typeof(IWorkloadSettingsStore));
            services.RemoveAll<IWorkloadSettingsStore>();
            services.Add(new ServiceDescriptor(
                typeof(IWorkloadSettingsStore),
                provider => new FaultingSettingsStore(
                    (IWorkloadSettingsStore)(registered.ImplementationInstance
                        ?? registered.ImplementationFactory?.Invoke(provider)
                        ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!)),
                    fault),
                registered.Lifetime));
        }));

    internal static WebApplicationFactory<Program> WithJudgeThatBlocksTheSwitch(WebApplicationFactory<Program> factory) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IWorkloadOrchestratorSettingsJudge>();
            services.AddSingleton<IWorkloadOrchestratorSettingsJudge>(new BlockingJudge());
        }));
}

internal sealed class BlockingJudge : IWorkloadOrchestratorSettingsJudge
{
    public Task<WorkloadSettingsVerdict> JudgeAsync(
        WorkloadOrchestratorSettings proposed, WorkloadSettingsHostFacts facts, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WorkloadSettingsVerdict
        {
            ActiveProvider = ManualProvider.Id,
            RequestedProvider = DockerProvider.Id,
            Blocks =
            [
                new WorkloadSettingsBlock
                {
                    Code = WorkloadSettingsBlockCodes.ProviderSwitchBlocked,
                    Provider = ManualProvider.Id,
                    Reason = "acme.zwave still runs",
                    Instances = [new WorkloadProviderSwitchBlocker { Id = Guid.NewGuid(), GroupId = "acme.zwave", WorkloadId = "controller" }],
                },
            ],
        });
}

internal sealed class FaultingSettingsStore(IWorkloadSettingsStore inner, Func<Exception> fault) : IWorkloadSettingsStore
{
    public Task<WorkloadOrchestratorSettings?> LoadAsync(CancellationToken cancellationToken = default) =>
        inner.LoadAsync(cancellationToken);

    public Task SaveAsync(WorkloadOrchestratorSettings document, CancellationToken cancellationToken = default) =>
        SaveAsync(document, Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsParts.All, cancellationToken);

    public async Task SaveAsync(
        WorkloadOrchestratorSettings document, Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsParts parts,
        CancellationToken cancellationToken = default)
    {
        await inner.SaveAsync(document, parts, cancellationToken);
        throw fault();
    }
}
