using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Domain.Permissions;
using ReeveWorkflow.Editor;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowPortTypesApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowPortTypesApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    public static TheoryData<string> CanvasReads() => new()
    {
        "api/workflow-blocks",
        "api/workflows/port-types",
    };

    [Theory]
    [MemberData(nameof(CanvasReads))]
    public async Task A_role_holding_only_blueprints_install_reads_every_canvas_read(string route)
    {
        await factory.SeedHouseholdMemberAsync();
        GrantOnlyBlueprintsInstall();

        var editorRead = await client.GetAsync("api/workflows");
        editorRead.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the caller under test holds no automations.manage, which is what makes its 200 a narrow one");

        var response = await client.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            $"an admin-built role holding blueprints.install and nothing else opens a blueprint preview, which "
            + $"reads {route} before it draws");
    }

    [Theory]
    [MemberData(nameof(CanvasReads))]
    public async Task An_anonymous_caller_is_refused_every_canvas_read(string route)
    {
        TestAuthHandler.UserId = Guid.Empty;

        var response = await client.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_vocabulary_carries_reeves_record_types()
    {
        await factory.SeedHouseholdMemberAsync();
        GrantOnlyBlueprintsInstall();

        var response = await client.GetAsync("api/workflows/port-types");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<PortTypeVocabularyResponse>();
        body.Should().NotBeNull();
        var names = body!.Types.Select(t => t.Name).ToArray();
        names.Should().Contain(["Device", "Room", "Scene"],
            "the editor seeds its registry from this route and must hear about Reeve's own domain types");
        names.Should().NotContain("DeviceCapability", "6.0.0 retired it as a port type");

        var device = body.Types.Single(t => t.Name == "Device");
        device.Aliases.Should().BeEmpty();
        device.WidensTo.Should().BeEmpty();
    }

    [Fact]
    public async Task The_vocabulary_carries_one_subtype_per_concrete_device_type_each_widening_to_device()
    {
        await factory.SeedHouseholdMemberAsync();
        GrantOnlyBlueprintsInstall();

        var body = await client.GetFromJsonAsync<PortTypeVocabularyResponse>("api/workflows/port-types");

        var subtypes = body!.Types.Where(t => t.Name.EndsWith("Device", StringComparison.Ordinal) && t.Name != "Device").ToArray();
        subtypes.Select(t => t.Name).Should().BeEquivalentTo(
            "SwitchDevice", "LightDevice", "OutletDevice", "SensorDevice", "ClimateDevice", "CoverDevice", "LockDevice", "FanDevice",
            "SmokeCoDetectorDevice", "GasDetectorDevice", "ValveDevice", "CoordinatorDevice", "SirenDevice", "HumidifierDevice",
            "WaterHeaterDevice", "VacuumDevice", "SceneControllerDevice", "MediaPlayerDevice", "AlarmControlPanelDevice", "CameraDevice");
        subtypes.Should().NotBeEmpty().And.OnlyContain(t => t.WidensTo.SequenceEqual(new[] { "Device" }));
    }

    private static void GrantOnlyBlueprintsInstall()
    {
        TestAuthHandler.ExcludedPermissions.Clear();
        foreach (var permission in PermissionCodes.All)
        {
            TestAuthHandler.ExcludedPermissions.Add(permission);
        }

        TestAuthHandler.ExcludedPermissions.Remove(PermissionCodes.BlueprintsInstall);
    }
}
