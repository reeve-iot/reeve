using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Api.IntegrationTests.ClusterHost.Helpers;
using Reeve.Contracts;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.ClusterHost.Automations;

[Collection("IntegrationTests")]
public sealed class AutomationsAcrossReplicasTests(ReeveApiFactory factory)
{
    private readonly HttpClient writer = factory.CreateClient();

    [Fact]
    public async Task An_automation_created_on_one_replica_runs_for_an_event_another_replica_sees()
    {
        await PrepareAsync();
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        var (device, automation) = await CreateAsync();

        await DeviceAutomationProbe.ClickAsync(replica.Services, device, "after-create");

        (await DeviceAutomationProbe.SettledRunsAsync(
                [factory.Services, replica.Services], automation.Triggers.Single().Id, atLeast: 1, "the other replica starts a run"))
            .Should().Be(1);
    }

    [Fact]
    public async Task An_automation_disabled_on_one_replica_no_longer_runs_for_an_event_another_replica_sees()
    {
        await PrepareAsync();
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        var (device, automation) = await CreateAsync();
        var trigger = automation.Triggers.Single().Id;
        IServiceProvider[] hosts = [factory.Services, replica.Services];
        await DeviceAutomationProbe.ClickAsync(replica.Services, device, "while-enabled");
        (await DeviceAutomationProbe.SettledRunsAsync(hosts, trigger, atLeast: 1, "the enabled automation runs")).Should().Be(1);

        await SetEnabledAsync(automation.Id, false);
        await DeviceAutomationProbe.ClickAsync(replica.Services, device, "while-disabled");
        await SetEnabledAsync(automation.Id, true);
        await DeviceAutomationProbe.ClickAsync(replica.Services, device, "enabled-again");

        (await DeviceAutomationProbe.SettledRunsAsync(hosts, trigger, atLeast: 2, "the automation runs again once it is enabled"))
            .Should().Be(2, "the event that arrived while the automation was disabled started nothing");
    }

    [Fact]
    public async Task An_automation_held_on_one_replica_no_longer_runs_for_an_event_another_replica_sees()
    {
        await PrepareAsync();
        await using var replica = await ReplicaHost.StartServingAsync(factory);
        var (device, automation) = await CreateAsync();
        var trigger = automation.Triggers.Single().Id;
        IServiceProvider[] hosts = [factory.Services, replica.Services];
        await DeviceAutomationProbe.ClickAsync(replica.Services, device, "before-hold");
        (await DeviceAutomationProbe.SettledRunsAsync(hosts, trigger, atLeast: 1, "the automation runs")).Should().Be(1);

        await PublishInputsAsync(automation.WorkflowId,
            """[{"name":"Room","displayName":"Room","type":"String","isRequired":true}]""");
        var held = (await writer.GetFromJsonAsync<AutomationResponse>($"api/automations/{automation.Id}"))!;
        held.IsEnabled.Should().BeFalse();
        held.IsSwitchedOn.Should().BeTrue();
        held.Holds.Should().ContainSingle();
        await DeviceAutomationProbe.ClickAsync(replica.Services, device, "while-held");
        await PublishInputsAsync(automation.WorkflowId, null);
        await DeviceAutomationProbe.ClickAsync(replica.Services, device, "lifted");

        (await DeviceAutomationProbe.SettledRunsAsync(hosts, trigger, atLeast: 2, "the automation runs again once nothing holds it"))
            .Should().Be(2, "the event that arrived while the automation was held started nothing");
    }

    private async Task PublishInputsAsync(Guid workflow, string? inputParametersJson)
    {
        var response = await writer.PutAsJsonAsync($"api/workflows/{workflow}",
            new UpdateWorkflowRequest("Hall light", null, SeededWorkflow.OneBlock, inputParametersJson, null));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task PrepareAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        factory.Clock.Reset();
    }

    private async Task<(Guid Device, AutomationResponse Automation)> CreateAsync()
    {
        var device = await HelpersAcrossReplicasTests.CreateDeviceAsync(factory, "hall-button");
        var workflow = await DeviceAutomationProbe.CreateWorkflowAsync(writer, "Hall light");
        var automation = await DeviceAutomationProbe.CreateAutomationAsync(
            writer, "Hall light", workflow, DeviceAutomationProbe.OnClick(device));
        return (device, automation);
    }

    private async Task SetEnabledAsync(Guid automation, bool enabled)
    {
        var response = await writer.PutAsJsonAsync($"api/automations/{automation}/enabled", new SetEnabledRequest(enabled));
        response.EnsureSuccessStatusCode();
    }
}
