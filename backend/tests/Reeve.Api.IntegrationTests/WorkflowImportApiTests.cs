using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowImportApiTests
{
    private const string ExportedDevice = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
    private const string ExportedRoom = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
    private const string Input = """{"id":"__workflow_input__","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}}""";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WorkflowImportApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    private static WorkflowImportRequest Import(
        string name, string definition, IReadOnlyDictionary<string, string>? devices = null, IReadOnlyDictionary<string, string>? rooms = null) =>
        new(new WorkflowExportDto("1.0", DateTimeOffset.UtcNow, name, null, definition, null, null), null, null, devices, rooms);

    private async Task<string?> StoredDefinitionAsync(string name)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var workflow = await db.WorkflowStore().Workflows.AsNoTracking().SingleOrDefaultAsync(w => w.Name == name);
        if (workflow is null)
        {
            return null;
        }

        return (await db.WorkflowStore().WorkflowVersions.AsNoTracking().Where(v => v.WorkflowId == workflow.Id)
            .OrderByDescending(v => v.VersionNumber).FirstAsync()).DefinitionJson;
    }

    [Fact]
    public async Task An_export_from_before_8_0_is_refused_and_nothing_of_it_is_stored()
    {
        await factory.SeedHouseholdMemberAsync();
        var preEight = $$$$"""
            {"nodes":[{{{{Input}}}},{"id":"set","blockTypeId":"SetDeviceState","position":{"x":1,"y":1},"configuration":{"DeviceId":"{{{{ExportedDevice}}}}","CanonicalCapabilityKey":"light.isOn","Kind":"Toggle","Value":true}}],
             "edges":[{"id":"e","sourceNodeId":"__workflow_input__","targetNodeId":"set","mappings":{}}]}
            """;

        var response = await client.PostAsJsonAsync("api/workflows/import", Import("Pre 8.0", preEight));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).Should().Contain("SetDeviceState");
        (await StoredDefinitionAsync("Pre 8.0")).Should().BeNull("a refused import stores nothing");
    }

    [Fact]
    public async Task A_current_export_is_stored_with_its_device_and_room_references_remapped_to_this_host()
    {
        await factory.SeedHouseholdMemberAsync();
        var localDevice = (await factory.CreateControllableDeviceAsync()).ToString();
        var localRoom = (await factory.CreateRoomAsync("Hall")).ToString();
        var definition = $$$$"""
            {"nodes":[{{{{Input}}}},
              {"id":"rooms","blockTypeId":"GetDevices","position":{"x":1,"y":1},"configuration":{}},
              {"id":"set","blockTypeId":"SetProperty","position":{"x":2,"y":2},"configuration":{},"typeArguments":{"T":"Boolean"}}],
             "edges":[
              {"id":"e1","sourceNodeId":"__workflow_input__","targetNodeId":"rooms","mappings":{"Room":{"type":"literal","literalValue":"{{{{ExportedRoom}}}}"}}},
              {"id":"e2","sourceNodeId":"__workflow_input__","targetNodeId":"set","mappings":{
                "Target":{"type":"literal","literalValue":{"deviceId":"{{{{ExportedDevice}}}}","key":"light.isOn"}},
                "Value":{"type":"literal","literalValue":true}}}]}
            """;

        var response = await client.PostAsJsonAsync("api/workflows/import", Import(
            "Current", definition,
            devices: new Dictionary<string, string> { [ExportedDevice] = localDevice },
            rooms: new Dictionary<string, string> { [ExportedRoom] = localRoom }));

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var stored = await StoredDefinitionAsync("Current");
        stored.Should().NotBeNull().And.Contain(localDevice).And.Contain(localRoom);
        stored.Should().NotContain(ExportedDevice).And.NotContain(ExportedRoom);
    }
}
