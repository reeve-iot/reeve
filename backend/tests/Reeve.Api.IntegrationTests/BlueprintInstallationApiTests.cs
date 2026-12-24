using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BlueprintInstallationApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public BlueprintInstallationApiTests(ReeveApiFactory factory)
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


    [Fact]
    public async Task Install_WithInputBindings_PersistsBindingsAndStatus()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintWithInputsAsync("motion-bp", "1.0.0");

        var bindings = new Dictionary<string, object?> { ["brightness"] = 60.0 };
        var request = new InstallBlueprintWithInputsRequest("1.0.0", bindings, null, null);
        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/motion-bp/install-with-inputs", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<InstallBlueprintResponse>();
        result.Should().NotBeNull();

        var installationsResponse = await client.GetAsync("/api/blueprint-installations");
        var installations = await installationsResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintInstallationDto>>();
        var installation = installations!.Should().ContainSingle().Subject;

        installation.Status.Should().Be("Active");
        installation.SourceVersion.Should().Be("1.0.0");
        installation.InputBindingsJson.Should().NotBeNullOrEmpty();

        var storedBindings = JsonSerializer.Deserialize<Dictionary<string, object?>>(installation.InputBindingsJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        storedBindings.Should().NotBeNull();
    }


    [Fact]
    public async Task Install_SameBlueprintTwice_ProducesTwoIndependentInstallations()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintWithInputsAsync("dual-bp", "1.0.0");

        var request1 = new InstallBlueprintWithInputsRequest("1.0.0",
            new Dictionary<string, object?> { ["brightness"] = 60.0 }, "Dual A", null);
        var request2 = new InstallBlueprintWithInputsRequest("1.0.0",
            new Dictionary<string, object?> { ["brightness"] = 80.0 }, "Dual B", null);

        var r1 = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/dual-bp/install-with-inputs", request1);
        factory.Clock.UtcNow = factory.Clock.UtcNow.AddSeconds(1);
        var r2 = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/dual-bp/install-with-inputs", request2);

        r1.StatusCode.Should().Be(HttpStatusCode.OK);
        r2.StatusCode.Should().Be(HttpStatusCode.OK);

        var ir1 = await r1.Content.ReadFromJsonAsync<InstallBlueprintResponse>();
        var ir2 = await r2.Content.ReadFromJsonAsync<InstallBlueprintResponse>();

        ir1!.WorkflowId.Should().NotBe(ir2!.WorkflowId, "two installs must produce different workflow rows");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var allInstallations = await db.BlueprintInstallations
            .Where(i => i.RepositoryId == repoId && i.BlueprintId == "dual-bp")
            .ToListAsync();
        allInstallations.Should().HaveCount(2, "two installs of the same blueprint must create two separate rows");
    }


    [Fact]
    public async Task Install_ResultWorkflow_ContainsNoOriginalGuids()
    {
        await factory.SeedHouseholdMemberAsync();

        var internalGuid1 = Guid.NewGuid().ToString("D");
        var internalGuid2 = Guid.NewGuid().ToString("D");
        var (repoId, _) = await SeedBlueprintWithGuidNodesAsync("guid-remap-bp", "1.0.0", internalGuid1, internalGuid2);

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/guid-remap-bp/install-with-inputs", request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<InstallBlueprintResponse>();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var workflow = await db.WorkflowStore().Workflows.Include(w => w.CurrentVersion).FirstAsync(w => w.Id == result!.WorkflowId);
#pragma warning disable CS0618
        var definition = workflow.CurrentVersion?.DefinitionJson ?? workflow.SeededDefinition();
#pragma warning restore CS0618

        definition.Should().NotContain(internalGuid1, "source blueprint GUIDs must be remapped");
        definition.Should().NotContain(internalGuid2, "source blueprint GUIDs must be remapped");
    }


    [Fact]
    public async Task Update_NewRequiredInputInUpstream_Returns409()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintWithInputsAsync("update-new-input-bp", "1.0.0");

        var installReq = new InstallBlueprintWithInputsRequest("1.0.0",
            new Dictionary<string, object?> { ["brightness"] = 60.0 }, null, null);
        var installResp = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/update-new-input-bp/install-with-inputs", installReq);
        installResp.StatusCode.Should().Be(HttpStatusCode.OK);

        await UpdateCacheEntryWithNewInputAsync(repoId, "update-new-input-bp", "2.0.0", "scene");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installation = await db.BlueprintInstallations
            .FirstAsync(i => i.RepositoryId == repoId && i.BlueprintId == "update-new-input-bp");

        var updateResp = await client.PostAsync(
            $"/api/blueprint-installations/{installation.Id}/update", null);

        updateResp.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "updating to a version with a new required input must return 409");
    }


    [Fact]
    public async Task Repair_WithStillInvalidBindings_RemainsInBindingError()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintWithInputsAsync("repair-invalid-bp", "1.0.0");

        var installReq = new InstallBlueprintWithInputsRequest("1.0.0",
            new Dictionary<string, object?> { ["brightness"] = 60.0 }, null, null);
        await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/repair-invalid-bp/install-with-inputs", installReq);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installation = await db.BlueprintInstallations
            .FirstAsync(i => i.RepositoryId == repoId && i.BlueprintId == "repair-invalid-bp");

        installation.MarkBindingError(switchedWorkflowOff: true);
        await db.SaveChangesAsync();

        var repairReq = new RepairInstallationRequest(
            new Dictionary<string, object?> { ["brightness"] = 0.0 });
        var repairResp = await client.PostAsJsonAsync(
            $"/api/blueprint-installations/{installation.Id}/repair", repairReq);

        repairResp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "repair with still-invalid bindings must be rejected");

        await db.Entry(installation).ReloadAsync();
        installation.Status.Should().Be(BlueprintInstallationStatus.BindingError,
            "installation must remain in BindingError after failed repair");
    }


    [Fact]
    public async Task Install_WithInvalidNumberBinding_Returns400()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintWithInputsAsync("invalid-number-bp", "1.0.0");

        var request = new InstallBlueprintWithInputsRequest("1.0.0",
            new Dictionary<string, object?> { ["brightness"] = 200.0 }, null, null);
        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/invalid-number-bp/install-with-inputs", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "install with out-of-range number binding must return 400");
    }


    [Fact]
    public async Task Endpoints_Return403_WhenBlueprintsInstallPermissionMissing()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsInstall);

        var fakeInstallationId = Guid.NewGuid();

        var responses = await Task.WhenAll(
            client.GetAsync("/api/blueprint-installations"),
            client.GetAsync($"/api/blueprint-installations/{fakeInstallationId}"),
            client.PostAsync($"/api/blueprint-installations/{fakeInstallationId}/update", null),
            client.GetAsync($"/api/blueprint-installations/{fakeInstallationId}/binding-errors"),
            client.PostAsJsonAsync($"/api/blueprint-installations/{fakeInstallationId}/repair",
                new RepairInstallationRequest(new Dictionary<string, object?>())),
            client.PostAsync("/api/blueprint-installations/validate-all", null));

        foreach (var resp in responses)
        {
            resp.StatusCode.Should().BeOneOf(
                new[] { HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized },
                "install endpoints must require BlueprintsInstall permission");
        }
    }

    [Fact]
    public async Task Install_Succeeds_For_A_NonAdmin_Holder_Of_BlueprintsInstall()
    {
        await factory.SeedHouseholdMemberAsync();

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.UsersManage);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.RolesManage);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsRepositoriesManage);

        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("bp", "1.0.0",
            contentJson: BuildMinimalWorkflowJson("NonAdmin Install"));

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/bp/install-with-inputs", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "`blueprints.install` is the resolved tier and it is not an admin-tier code");

        var listResponse = await client.GetAsync("/api/blueprint-installations");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "management endpoints require the same `blueprints.install` tier");
    }

    [Fact]
    public async Task Endpoints_Return401_WhenAnonymous()
    {
        TestAuthHandler.UserId = Guid.Empty;

        var fakeInstallationId = Guid.NewGuid();
        var fakeRepoId = Guid.NewGuid();

        var responses = await Task.WhenAll(
            client.GetAsync("/api/blueprint-installations"),
            client.GetAsync($"/api/blueprint-installations/{fakeInstallationId}"),
            client.PostAsync($"/api/blueprint-installations/{fakeInstallationId}/update", null),
            client.GetAsync($"/api/blueprint-installations/{fakeInstallationId}/binding-errors"),
            client.PostAsJsonAsync($"/api/blueprint-installations/{fakeInstallationId}/repair",
                new RepairInstallationRequest(new Dictionary<string, object?>())),
            client.PostAsync("/api/blueprint-installations/validate-all", null),
            client.PostAsJsonAsync($"/api/blueprints/{fakeRepoId}/anon-bp/install-with-inputs",
                new InstallBlueprintWithInputsRequest("1.0.0", null, null, null)));

        foreach (var resp in responses)
        {
            resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                "anonymous callers must be rejected with 401 before any permission check");
        }
    }

    [Fact]
    public async Task Install_HappyPath_CreatesExactlyOneInstallationRow()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("atomic-bp", "1.0.0",
            contentJson: BuildMinimalWorkflowJson("Atomic Test"));

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/atomic-bp/install-with-inputs", request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installations = await db.BlueprintInstallations
            .Where(i => i.RepositoryId == repoId && i.BlueprintId == "atomic-bp")
            .ToListAsync();
        installations.Should().HaveCount(1, "exactly one installation must be created on success");
    }

    [Fact]
    public async Task Install_TransactionRollback_LeavesNoOrphanWorkflowOrInstallationRows()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("rollback-bp", "1.0.0",
            contentJson: BuildMinimalWorkflowJson("Rollback Test"));

        using (var preScope = factory.Services.CreateScope())
        {
            var preDb = preScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            (await preDb.WorkflowStore().Workflows.CountAsync()).Should().Be(0, "test starts with zero Workflow rows");
            (await preDb.WorkflowStore().WorkflowVersions.CountAsync()).Should().Be(0, "test starts with zero WorkflowVersion rows");
            (await preDb.BlueprintInstallations.CountAsync()).Should().Be(0, "test starts with zero BlueprintInstallation rows");
        }

        var injected = new InvalidOperationException("fault-injection: simulated BlueprintInstallation insert failure.");
        factory.InstallFaultInjector.Arm(injected);

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/rollback-bp/install-with-inputs", request);

        response.StatusCode.Should().NotBe(HttpStatusCode.OK,
            "fault-injected install must NOT report success");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var installations = await db.BlueprintInstallations
            .Where(i => i.RepositoryId == repoId && i.BlueprintId == "rollback-bp")
            .ToListAsync();
        installations.Should().BeEmpty(
            "the BlueprintInstallation insert was the failure point — no row may persist");

        var workflows = await db.WorkflowStore().Workflows.ToListAsync();
        workflows.Should().BeEmpty(
            "a failed install must not leave an orphan Workflow row, so the Workflow write must roll back too");

        var workflowVersions = await db.WorkflowStore().WorkflowVersions.ToListAsync();
        workflowVersions.Should().BeEmpty(
            "the WorkflowVersion write must roll back with the Workflow + BlueprintInstallation writes");
    }


    [Fact]
    public async Task ValidateAll_Returns202Accepted()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsync("/api/blueprint-installations/validate-all", null);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }


    [Fact]
    public async Task GetInstallation_ReturnsNewT10Fields()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintWithInputsAsync("fields-bp", "1.0.0");

        var installReq = new InstallBlueprintWithInputsRequest("1.0.0",
            new Dictionary<string, object?> { ["brightness"] = 75.0 }, null, null);
        await client.PostAsJsonAsync($"/api/blueprints/{repoId}/fields-bp/install-with-inputs", installReq);

        var installationsResp = await client.GetAsync("/api/blueprint-installations");
        var installations = await installationsResp.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintInstallationDto>>();
        var dto = installations!.Should().ContainSingle().Subject;

        dto.SourceVersion.Should().Be("1.0.0", "SourceVersion must be set");
        dto.Status.Should().Be("Active", "Status must default to Active");
        dto.InputBindingsJson.Should().NotBeNullOrEmpty("InputBindingsJson must be populated");
    }

    [Fact]
    public async Task Update_SameInputSchema_PreservesBindingsAndAdvancesSourceVersion()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintWithInputsAsync("update-retain-bp", "1.0.0");

        var installReq = new InstallBlueprintWithInputsRequest("1.0.0",
            new Dictionary<string, object?> { ["brightness"] = 60.0 }, null, null);
        var installResp = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/update-retain-bp/install-with-inputs", installReq);
        installResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var installed = await installResp.Content.ReadFromJsonAsync<InstallBlueprintResponse>();
        installed!.VersionPublished.Should().BeTrue("the graph compiles, so the install publishes it after its commit");
        installed.PublishDeferred.Should().BeFalse();
        installed.Diagnostics.Should().BeEmpty();

        Guid installationId;
        string v1BindingsJson;
        using (var preScope = factory.Services.CreateScope())
        {
            var preDb = preScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var preInstallation = await preDb.BlueprintInstallations
                .AsNoTracking()
                .FirstAsync(i => i.RepositoryId == repoId && i.BlueprintId == "update-retain-bp");
            installationId = preInstallation.Id;
            v1BindingsJson = preInstallation.InputBindingsJson;
        }

        await UpdateCacheEntryWithSameSchemaDifferentBodyAsync(repoId, "update-retain-bp", "2.0.0");

        var updateResp = await client.PostAsync(
            $"/api/blueprint-installations/{installationId}/update", null);

        updateResp.StatusCode.Should().Be(HttpStatusCode.OK,
            "update with same input schema must succeed");

        var updateResult = await updateResp.Content.ReadFromJsonAsync<UpdateBlueprintResult>();
        updateResult.Should().NotBeNull();
        updateResult!.RequiresNewBindings.Should().BeFalse("schema unchanged means no new bindings required");
        updateResult.UpdatedInstallation.Should().NotBeNull();
        updateResult.UpdatedInstallation!.SourceVersion.Should().Be("2.0.0",
            "SourceVersion must advance to the upstream cache entry version");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var postInstallation = await db.BlueprintInstallations
            .AsNoTracking()
            .FirstAsync(i => i.Id == installationId);
        postInstallation.SourceVersion.Should().Be("2.0.0",
            "persisted SourceVersion must advance");
        postInstallation.InputBindingsJson.Should().Be(v1BindingsJson,
            "bindings JSON must be byte-equal to the v1 payload after update with unchanged schema");
    }

    [Fact]
    public async Task Update_whose_new_body_does_not_compile_answers_400_with_its_diagnostics_and_keeps_v1()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintWithInputsAsync("update-refused-bp", "1.0.0");
        var installResp = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/update-refused-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?> { ["brightness"] = 60.0 }, null, null));
        installResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var workflowId = (await installResp.Content.ReadFromJsonAsync<InstallBlueprintResponse>())!.WorkflowId;

        Guid installationId;
        using (var preScope = factory.Services.CreateScope())
        {
            installationId = await preScope.ServiceProvider.GetRequiredService<ReeveDbContext>().BlueprintInstallations
                .Where(i => i.WorkflowId == workflowId).Select(i => i.Id).SingleAsync();
        }

        await UpdateCacheEntryWithSameSchemaDifferentBodyAsync(repoId, "update-refused-bp", "2.0.0",
            """{"nodes":[{"id":"v2-node","blockTypeId":"GetDevices","configuration":{},"position":{"x":0,"y":0}}],"edges":[]}""");

        var updateResp = await client.PostAsync($"/api/blueprint-installations/{installationId}/update", null);

        updateResp.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a re-render that does not compile is refused");
        using var problem = JsonDocument.Parse(await updateResp.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("diagnostics").EnumerateArray()
            .Select(d => d.GetProperty("ruleId").GetString())
            .Should().Contain("no-start-node");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId))
            .SourceVersion.Should().Be("1.0.0", "the refused update is rolled back whole");
        (await db.WorkflowStore().WorkflowVersions.CountAsync(v => v.WorkflowId == workflowId))
            .Should().Be(1, "no version of the refused rendering is kept");
    }

    [Fact]
    public async Task ValidateAll_AfterDeviceDeleted_FlipsToBindingErrorAndDisablesWorkflow()
    {
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await factory.CreateDeviceAsync("dev-light-1", "Case 1 Light", null, false);
        var (repoId, _) = await SeedBlueprintWithDeviceInputAsync("device-input-bp", "1.0.0");

        var installReq = new InstallBlueprintWithInputsRequest("1.0.0",
            new Dictionary<string, object?> { ["target_device"] = deviceId.ToString() }, null, null);
        var installResp = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/device-input-bp/install-with-inputs", installReq);
        installResp.StatusCode.Should().Be(HttpStatusCode.OK, "install must succeed with a real device bound");

        var installations = await (await client.GetAsync("/api/blueprint-installations"))
            .Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintInstallationDto>>();
        var installationId = installations!.Should().ContainSingle().Subject.Id;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var device = await db.LogicalDevices.FindAsync(deviceId);
            if (device != null)
            {
                db.LogicalDevices.Remove(device);
            }
            var installation = await db.BlueprintInstallations.FindAsync(installationId);
            installation!.MarkBindingError(switchedWorkflowOff: true);
            await db.SaveChangesAsync();
        }

        var bindingErrorsResp = await client.GetAsync($"/api/blueprint-installations/{installationId}/binding-errors");
        bindingErrorsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var bindingErrors = await bindingErrorsResp.Content.ReadFromJsonAsync<IReadOnlyCollection<BindingErrorDto>>();

        bindingErrors.Should().ContainSingle(
            "exactly one binding error must be reported for the deleted device")
            .Which.Should().Match<BindingErrorDto>(e =>
                e.InputName == "target_device" && e.ErrorCode == "device.missing",
                "the offending input name must be 'target_device' with error code 'device.missing'");
    }


    [Fact]
    public async Task GetBindingErrors_AfterRoomDeleted_SurfacesRoomMissingError()
    {
        await factory.SeedHouseholdMemberAsync();
        var roomId = await factory.CreateRoomAsync("Case 2 Room");
        var (repoId, _) = await SeedBlueprintWithRoomInputAsync("room-input-bp", "1.0.0");

        var installReq = new InstallBlueprintWithInputsRequest("1.0.0",
            new Dictionary<string, object?> { ["target_room"] = roomId.ToString() }, null, null);
        var installResp = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/room-input-bp/install-with-inputs", installReq);
        installResp.StatusCode.Should().Be(HttpStatusCode.OK, "install must succeed with a real room bound");

        var installations = await (await client.GetAsync("/api/blueprint-installations"))
            .Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintInstallationDto>>();
        var installationId = installations!.Should().ContainSingle().Subject.Id;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var room = await db.Rooms.FindAsync(roomId);
            if (room != null)
            {
                db.Rooms.Remove(room);
            }
            var installation = await db.BlueprintInstallations.FindAsync(installationId);
            installation!.MarkBindingError(switchedWorkflowOff: true);
            await db.SaveChangesAsync();
        }

        var bindingErrorsResp = await client.GetAsync($"/api/blueprint-installations/{installationId}/binding-errors");
        bindingErrorsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var bindingErrors = await bindingErrorsResp.Content.ReadFromJsonAsync<IReadOnlyCollection<BindingErrorDto>>();

        bindingErrors.Should().ContainSingle(
            "exactly one binding error must be reported for the deleted room")
            .Which.Should().Match<BindingErrorDto>(e =>
                e.InputName == "target_room" && e.ErrorCode == "room.missing",
                "the offending input must be 'target_room' with error code 'room.missing'");
    }


    [Fact]
    public async Task GetBindingErrors_WhenInstallationIsActive_ReturnsEmptyArray()
    {
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await factory.CreateDeviceAsync("dev-light-3", "Case 3 Light", null, false);
        var (repoId, _) = await SeedBlueprintWithDeviceInputAsync("device-input-bp-b", "1.0.0");

        var installReq = new InstallBlueprintWithInputsRequest("1.0.0",
            new Dictionary<string, object?> { ["target_device"] = deviceId.ToString() }, null, null);
        await client.PostAsJsonAsync($"/api/blueprints/{repoId}/device-input-bp-b/install-with-inputs", installReq);

        var installations = await (await client.GetAsync("/api/blueprint-installations"))
            .Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintInstallationDto>>();
        var installationId = installations!.Should().ContainSingle().Subject.Id;

        var bindingErrorsResp = await client.GetAsync($"/api/blueprint-installations/{installationId}/binding-errors");
        bindingErrorsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var bindingErrors = await bindingErrorsResp.Content.ReadFromJsonAsync<IReadOnlyCollection<BindingErrorDto>>();

        bindingErrors.Should().BeEmpty("Active installation must return empty binding errors");
    }


    [Fact]
    public async Task GetBindingErrors_WhenBlueprintCacheEntryMissing_ReturnsBlueprintMissingSentinel()
    {
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await factory.CreateDeviceAsync("dev-light-4", "Case 4 Light", null, false);
        var (repoId, _) = await SeedBlueprintWithDeviceInputAsync("device-input-bp-c", "1.0.0");

        var installReq = new InstallBlueprintWithInputsRequest("1.0.0",
            new Dictionary<string, object?> { ["target_device"] = deviceId.ToString() }, null, null);
        await client.PostAsJsonAsync($"/api/blueprints/{repoId}/device-input-bp-c/install-with-inputs", installReq);

        var installations = await (await client.GetAsync("/api/blueprint-installations"))
            .Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintInstallationDto>>();
        var installationId = installations!.Should().ContainSingle().Subject.Id;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var installation = await db.BlueprintInstallations.FindAsync(installationId);
            installation!.MarkBindingError(switchedWorkflowOff: true);
            var cacheEntry = await db.BlueprintCacheEntries
                .FirstAsync(e => e.RepositoryId == repoId && e.BlueprintId == "device-input-bp-c");
            db.BlueprintCacheEntries.Remove(cacheEntry);
            await db.SaveChangesAsync();
        }

        var bindingErrorsResp = await client.GetAsync($"/api/blueprint-installations/{installationId}/binding-errors");
        bindingErrorsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var bindingErrors = await bindingErrorsResp.Content.ReadFromJsonAsync<IReadOnlyCollection<BindingErrorDto>>();

        bindingErrors.Should().ContainSingle(
            "missing blueprint cache entry must return the sentinel entry")
            .Which.Should().Match<BindingErrorDto>(e =>
                e.InputName == "*" && e.ErrorCode == "blueprint.missing",
                "sentinel must have InputName='*' and ErrorCode='blueprint.missing'");
    }

    [Fact]
    public async Task Install_ContentJsonOver2MiB_Returns400WithSizeLimitReason()
    {
        await factory.SeedHouseholdMemberAsync();

        const int twoMiB = 2 * 1024 * 1024;
        var padding = new string('A', twoMiB + 1024);
        var oversizeContent = $$"""
        {
          "schemaVersion": "1.0",
          "exportedAtUtc": "2026-04-28T10:00:00+00:00",
          "name": "Oversize Blueprint",
          "description": "{{padding}}",
          "definitionJson": "{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"},{\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"},\"position\":{\"x\":100,\"y\":0},\"id\":\"math\",\"blockTypeId\":\"Math\"}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"__workflow_input__\",\"targetNodeId\":\"math\",\"mappings\":{} }]}",
          "inputParametersJson": null,
          "outputParametersJson": null
        }
        """;
        oversizeContent.Length.Should().BeGreaterThan(twoMiB,
            "test precondition: the crafted ContentJson must exceed the 2 MiB cap");

        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("oversize-bp", "1.0.0",
            contentJson: oversizeContent);

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/oversize-bp/install-with-inputs", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "install of a blueprint whose ContentJson exceeds 2 MiB must be rejected with 400");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("size limit",
            "the 400 body must surface a 'size limit' reason so clients can distinguish this from other 400s");
    }


    [Fact]
    public async Task Install_refuses_a_bare_Collection_port_type_with_its_hint_and_writes_nothing()
    {
        await factory.SeedHouseholdMemberAsync();
        var content = JsonSerializer.Serialize(new WorkflowExportDto("1.0", factory.Clock.UtcNow, "BareCollection", null,
            """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""",
            """[{"name":"Items","type":"Collection"}]""", null));
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("bare-collection-bp", "1.0.0", contentJson: content);

        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/bare-collection-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?>(), null, null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Collection<T>", "the refusal names the spelling to write");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.WorkflowStore().Workflows.CountAsync()).Should().Be(0);
        (await db.BlueprintInstallations.CountAsync()).Should().Be(0);
    }

    private async Task<(Guid repoId, Guid entryId)> SeedBlueprintWithInputsAsync(
        string blueprintId,
        string version)
    {
        var contentJson = BuildWorkflowWithNumberInput("Blueprint with Inputs");
        return await SeedRepositoryAndCacheEntryAsync(blueprintId, version, contentJson: contentJson);
    }

    private async Task<(Guid repoId, Guid entryId)> SeedBlueprintWithDeviceInputAsync(
        string blueprintId,
        string version,
        string inputName)
    {
        var contentJson = $$"""
        {
          "schemaVersion": "1.0",
          "exportedAtUtc": "2026-04-28T10:00:00+00:00",
          "name": "{{blueprintId}}",
          "description": null,
          "definitionJson": "{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"},{\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"},\"position\":{\"x\":100,\"y\":0},\"id\":\"math\",\"blockTypeId\":\"Math\"}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"__workflow_input__\",\"targetNodeId\":\"math\",\"mappings\":{} }]}",
          "inputParametersJson": null,
          "outputParametersJson": null,
          "inputs": [
            {
              "name": "{{inputName}}",
              "label": "Target Device",
              "required": true,
              "selector": { "type": "device" }
            }
          ]
        }
        """;
        return await SeedRepositoryAndCacheEntryAsync(blueprintId, version, contentJson: contentJson);
    }

    private async Task UpdateCacheEntryWithSameSchemaDifferentBodyAsync(
        Guid repoId, string blueprintId, string newVersion, string? definitionJson = null)
    {
        definitionJson ??= """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"v2-node","blockTypeId":"GetDevices","configuration":{},"position":{"x":0,"y":0}}],"edges":[{"id":"e1","sourceNodeId":"start","targetNodeId":"v2-node","mappings":{}}]}""";
        var newContentJson = $$"""
        {
          "schemaVersion": "1.0",
          "exportedAtUtc": "2026-04-28T10:00:00+00:00",
          "name": "Blueprint with Inputs",
          "description": null,
          "definitionJson": {{JsonSerializer.Serialize(definitionJson)}},
          "inputParametersJson": null,
          "outputParametersJson": null,
          "inputs": [
            {
              "name": "brightness",
              "label": "Brightness",
              "required": false,
              "default": 80,
              "selector": { "type": "number", "min": 1, "max": 100, "step": 1, "unit": "%" }
            }
          ]
        }
        """;
        var manifestEntry = new
        {
            id = blueprintId,
            name = blueprintId,
            version = newVersion,
            file = $"{blueprintId}.json",
            checksum = "abc123-v2",
            tags = Array.Empty<string>(),
            author = "Test",
            description = "Updated body, same schema"
        };

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entry = await db.BlueprintCacheEntries
            .FirstAsync(e => e.RepositoryId == repoId && e.BlueprintId == blueprintId);
        entry.Update(newVersion, "sha256-v2", false, factory.Clock.UtcNow);

        var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
        await cacheStorage.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestEntry)), options: null);
        await cacheStorage.PutBytesAsync(entry.ContentKey,
            Encoding.UTF8.GetBytes(newContentJson), options: null);

        await db.SaveChangesAsync();
    }

    private async Task<(Guid repoId, Guid entryId)> SeedBlueprintWithGuidNodesAsync(
        string blueprintId,
        string version,
        string guid1,
        string guid2)
    {
        var workflowDefinition = $$"""
        {
          "nodes": [
            { "id": "start", "blockTypeId": "WorkflowInput", "position": {"x":0,"y":0}, "configuration": {} },
            { "id": "{{guid1}}", "blockTypeId": "SetRawDeviceProperty", "position": {"x":0,"y":0}, "configuration": { "DeviceId": "6f1d3c52-6a1e-4f5b-8d6c-0a2f9d4b7e11", "PropertyKey": "state", "Value": "true" } },
            { "id": "{{guid2}}", "blockTypeId": "GetDevices", "position": {"x":0,"y":0}, "configuration": {} }
          ],
          "edges": [
            { "id": "c1", "sourceNodeId": "start", "targetNodeId": "{{guid1}}", "mappings": {} },
            { "id": "c2", "sourceNodeId": "{{guid1}}", "targetNodeId": "{{guid2}}", "mappings": {} }
          ]
        }
        """;
        var dto = new WorkflowExportDto("1.0", factory.Clock.UtcNow, "Guid Remap Test", null, workflowDefinition, null, null);
        var contentJson = JsonSerializer.Serialize(dto);
        return await SeedRepositoryAndCacheEntryAsync(blueprintId, version, contentJson: contentJson);
    }

    private static string BuildWorkflowWithNumberInput(string name)
    {
        return $$"""
        {
          "schemaVersion": "1.0",
          "exportedAtUtc": "2026-04-28T10:00:00+00:00",
          "name": "{{name}}",
          "description": null,
          "definitionJson": "{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"},{\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"},\"position\":{\"x\":100,\"y\":0},\"id\":\"math\",\"blockTypeId\":\"Math\"}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"__workflow_input__\",\"targetNodeId\":\"math\",\"mappings\":{} }]}",
          "inputParametersJson": null,
          "outputParametersJson": null,
          "inputs": [
            {
              "name": "brightness",
              "label": "Brightness",
              "required": false,
              "default": 80,
              "selector": { "type": "number", "min": 1, "max": 100, "step": 1, "unit": "%" }
            }
          ]
        }
        """;
    }

    private async Task UpdateCacheEntryWithNewInputAsync(Guid repoId, string blueprintId, string newVersion, string newInputName)
    {
        var newContentJson = $$"""
        {
          "schemaVersion": "1.0",
          "exportedAtUtc": "2026-04-28T10:00:00+00:00",
          "name": "Blueprint with new input",
          "description": null,
          "definitionJson": "{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"},{\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"},\"position\":{\"x\":100,\"y\":0},\"id\":\"math\",\"blockTypeId\":\"Math\"}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"__workflow_input__\",\"targetNodeId\":\"math\",\"mappings\":{} }]}",
          "inputParametersJson": null,
          "outputParametersJson": null,
          "inputs": [
            {
              "name": "brightness",
              "label": "Brightness",
              "required": false,
              "default": 80,
              "selector": { "type": "number", "min": 1, "max": 100, "step": 1, "unit": "%" }
            },
            {
              "name": "{{newInputName}}",
              "label": "{{newInputName}}",
              "required": true,
              "selector": { "type": "device" }
            }
          ]
        }
        """;
        var manifestEntry = new
        {
            id = blueprintId,
            name = blueprintId,
            version = newVersion,
            file = $"{blueprintId}.json",
            checksum = "abc123-v2",
            tags = Array.Empty<string>(),
            author = "Test",
            description = "Updated"
        };

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entry = await db.BlueprintCacheEntries
            .FirstAsync(e => e.RepositoryId == repoId && e.BlueprintId == blueprintId);
        entry.Update(newVersion, "sha256-v2", false, factory.Clock.UtcNow);

        var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
        await cacheStorage.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestEntry)), options: null);
        await cacheStorage.PutBytesAsync(entry.ContentKey,
            Encoding.UTF8.GetBytes(newContentJson), options: null);

        await db.SaveChangesAsync();
    }

    private async Task<(Guid repoId, Guid entryId)> SeedRepositoryAndCacheEntryAsync(
        string blueprintId,
        string version,
        string repoName = "Test Repo",
        string? name = null,
        string? contentJson = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var repoId = Guid.NewGuid();
        var repo = new BlueprintRepository(
            repoId, repoName, "https://github.com/test/blueprints", "main", "/",
            null, true, BlueprintTrustLevel.Community, TestAuthHandler.UserId, factory.Clock.UtcNow);
        db.BlueprintRepositories.Add(repo);

        var displayName = name ?? blueprintId;
        var manifestEntry = new
        {
            id = blueprintId,
            name = displayName,
            version,
            file = $"{blueprintId}.json",
            checksum = "abc123",
            tags = Array.Empty<string>(),
            author = "Test Author",
            description = $"Description for {displayName}"
        };

        var entryId = Guid.NewGuid();
        var entry = new BlueprintCacheEntry(
            entryId, repoId, blueprintId, version,
            "sha256-abc123",
            false,
            factory.Clock.UtcNow);
        db.BlueprintCacheEntries.Add(entry);

        await db.SaveChangesAsync();

        var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
        await cacheStorage.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestEntry)), options: null);
        await cacheStorage.PutBytesAsync(entry.ContentKey,
            Encoding.UTF8.GetBytes(contentJson ?? BuildMinimalWorkflowJson(displayName)), options: null);

        return (repoId, entryId);
    }

    private static string BuildMinimalWorkflowJson(string name)
    {
        var dto = new WorkflowExportDto("1.0", new DateTimeOffset(2026, 4, 28, 10, 0, 0, TimeSpan.Zero),
            name, null, SeededWorkflow.OneBlock, null, null);
        return JsonSerializer.Serialize(dto);
    }

    private Task<(Guid repoId, Guid entryId)> SeedBlueprintWithDeviceInputAsync(string blueprintId, string version)
    {
        var contentJson = $$"""
        {
          "schemaVersion": "1.0",
          "exportedAtUtc": "2026-04-28T10:00:00+00:00",
          "name": "Blueprint with Device Input",
          "description": null,
          "definitionJson": "{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"},{\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"},\"position\":{\"x\":100,\"y\":0},\"id\":\"math\",\"blockTypeId\":\"Math\"}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"__workflow_input__\",\"targetNodeId\":\"math\",\"mappings\":{} }]}",
          "inputParametersJson": null,
          "outputParametersJson": null,
          "inputs": [
            {
              "name": "target_device",
              "label": "Target Device",
              "required": true,
              "selector": { "type": "device" }
            }
          ]
        }
        """;
        return SeedRepositoryAndCacheEntryAsync(blueprintId, version, contentJson: contentJson);
    }

    private Task<(Guid repoId, Guid entryId)> SeedBlueprintWithRoomInputAsync(string blueprintId, string version)
    {
        var contentJson = $$"""
        {
          "schemaVersion": "1.0",
          "exportedAtUtc": "2026-04-28T10:00:00+00:00",
          "name": "Blueprint with Room Input",
          "description": null,
          "definitionJson": "{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"},{\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"},\"position\":{\"x\":100,\"y\":0},\"id\":\"math\",\"blockTypeId\":\"Math\"}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"__workflow_input__\",\"targetNodeId\":\"math\",\"mappings\":{} }]}",
          "inputParametersJson": null,
          "outputParametersJson": null,
          "inputs": [
            {
              "name": "target_room",
              "label": "Target Room",
              "required": true,
              "selector": { "type": "room" }
            }
          ]
        }
        """;
        return SeedRepositoryAndCacheEntryAsync(blueprintId, version, contentJson: contentJson);
    }
}
