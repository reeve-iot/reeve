using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests.Scripting;

[Collection("IntegrationTests")]
public sealed class ScriptingPermissionTests : IDisposable
{
    private const string SentinelEnvVarName = "SCRIPT_SECRET_SENTINEL";
    private const string SentinelValue = "DEADBEEF";

    private static readonly string SentinelExfiltrationCode =
        $"""
        Output["secret"] = System.Environment.GetEnvironmentVariable("{SentinelEnvVarName}") ?? "<null>";
        Output["hostname"] = System.IO.File.ReadAllText("/etc/hostname").Trim();
        """;

    private static readonly string ScriptingDefinitionJson = MakeScriptingDefinition(SentinelExfiltrationCode);
    private static readonly string NonScriptingDefinitionJson = SeededWorkflow.StartOnly;

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly ScriptPluginBlockFactory.Registration scriptPlugin;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public ScriptingPermissionTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        scriptPlugin = ScriptPluginBlockFactory.RegisterIn(factory.Services.GetRequiredService<WorkflowBlockRegistry>());

        Environment.SetEnvironmentVariable(SentinelEnvVarName, SentinelValue);
    }

    public void Dispose()
    {
        scriptPlugin.Dispose();
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
        Environment.SetEnvironmentVariable(SentinelEnvVarName, null);
    }

    private static string MakeScriptingDefinition(string code)
    {
        var def = new
        {
            nodes = new object[]
            {
                new
                {
                    id = "start",
                    blockTypeId = "WorkflowInput",
                    position = new { x = 0, y = 100 },
                    configuration = new { }
                },
                new
                {
                    id = "script",
                    blockTypeId = "CSharpScript",
                    position = new { x = 100, y = 100 },
                    configuration = new { Code = code }
                }
            },
            edges = new object[]
            {
                new { id = "e_start_script", sourceNodeId = "start", targetNodeId = "script", mappings = new { } }
            }
        };
        return JsonSerializer.Serialize(def);
    }

    private async Task<Guid> SeedAutomationsManagerAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var initializer = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDatabaseInitializer>();
        await initializer.InitializeAsync();

        var roleId = Guid.NewGuid();
        db.Roles.Add(new Reeve.Domain.Entities.Role(roleId, $"AutoEditor-{roleId:N}", "test role: automations.manage only", false));

        var permByCode = await db.Permissions.AsNoTracking()
            .ToDictionaryAsync(p => p.Code, p => p.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var code in new[] { PermissionCodes.AutomationsManage, PermissionCodes.DevicesView })
        {
            if (permByCode.TryGetValue(code, out var pid))
                db.RolePermissions.Add(new Reeve.Domain.Entities.RolePermission(roleId, pid));
        }

        var userId = Guid.NewGuid();
        db.Users.Add(new Reeve.Domain.Entities.User(userId, $"u_auto_{userId:N}", "u_auto", $"u_auto_{userId:N}@example.com", Reeve.Domain.Entities.UserStatus.Active, false));
        db.UserRoles.Add(new Reeve.Domain.Entities.UserRole(userId, roleId, factory.Clock.UtcNow));
        await db.SaveChangesAsync();
        return userId;
    }

    private async Task SetScriptingAsync(Guid userId, bool granted)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var roleId = await db.UserRoles.Where(ur => ur.UserId == userId).Select(ur => ur.RoleId).SingleAsync();
        var permissionId = await db.Permissions.Where(p => p.Code == PermissionCodes.WorkflowsScripting).Select(p => p.Id).SingleAsync();
        var existing = await db.RolePermissions.Where(rp => rp.RoleId == roleId && rp.PermissionId == permissionId).ToListAsync();
        if (granted && existing.Count == 0)
            db.RolePermissions.Add(new Reeve.Domain.Entities.RolePermission(roleId, permissionId));
        else if (!granted)
            db.RolePermissions.RemoveRange(existing);
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedAdminAsync()
    {
        using var scope = factory.Services.CreateScope();
        var initializer = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDatabaseInitializer>();
        await initializer.InitializeAsync();

        return await factory.CreateUserAsync($"admin_scripting_{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
    }

    [Fact]
    public async Task Create_WithCSharpScript_AsMgmtUser_Returns403_AndNoWorkflowCreated()
    {
        var userId = await SeedAutomationsManagerAsync();
        TestAuthHandler.UserId = userId;
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkflowsScripting);

        var request = new CreateWorkflowRequest(
            Name: $"zzScripting_rce_{Guid.NewGuid():N}",
            Description: "should be denied",
            DefinitionJson: ScriptingDefinitionJson,
            InputParametersJson: null,
            OutputParametersJson: null);

        var response = await client.PostAsJsonAsync("/api/workflows", request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "automations.manage without workflows.scripting must not create a CSharpScript workflow");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(SentinelValue,
            "the 403 denial message must not contain the sentinel/secret value");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var created = await db.WorkflowStore().Workflows.AnyAsync(w => w.CreatedByUserId == userId && w.Name.StartsWith("zzScripting_rce_"));
        created.Should().BeFalse("the workflow row must NOT have been created");
    }

    [Fact]
    public async Task Create_WithPascalCasedCSharpScript_AsMgmtUser_Returns403()
    {
        var userId = await SeedAutomationsManagerAsync();
        TestAuthHandler.UserId = userId;
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkflowsScripting);

        var pascalCased = """
        {"Nodes":[
            {"Id":"start","BlockTypeId":"WorkflowInput","Position":{"x":0,"y":100},"Config":{}},
            {"Id":"script","BlockTypeId":"CSharpScript","Position":{"x":100,"y":100},"Config":{"Code":"Output[\"x\"] = 1;"}}],
         "Edges":[{"Id":"e","SourceNodeId":"start","TargetNodeId":"script","Mappings":[]}]}
        """;

        var request = new CreateWorkflowRequest(
            Name: $"zzScripting_case_{Guid.NewGuid():N}",
            Description: "a differently cased definition must be gated too",
            DefinitionJson: pascalCased,
            InputParametersJson: null,
            OutputParametersJson: null);

        var response = await client.PostAsJsonAsync("/api/workflows", request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the casing of the property names is not a permission");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var created = await db.WorkflowStore().Workflows.AnyAsync(w => w.CreatedByUserId == userId && w.Name.StartsWith("zzScripting_case_"));
        created.Should().BeFalse("the workflow row must NOT have been created");
    }

    [Fact]
    public async Task WorkflowsScriptingPermission_AbsentFromNonAdminSeededRoles()
    {
        using var scope = factory.Services.CreateScope();
        var initializer = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDatabaseInitializer>();
        await initializer.InitializeAsync();

        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var nonAdminRoleIds = new[]
        {
            SeedIds.HouseholdMemberRoleId,
            SeedIds.ReadOnlyViewerRoleId,
            SeedIds.FamilyMemberRoleId,
            SeedIds.PowerUserRoleId,
            SeedIds.GuestRoleId
        };

        var scriptingPermissionExists = await db.Permissions
            .AnyAsync(p => p.Code == PermissionCodes.WorkflowsScripting);
        scriptingPermissionExists.Should().BeTrue("workflows.scripting must be seeded in the permissions table");

        foreach (var roleId in nonAdminRoleIds)
        {
            var hasScripting = await db.RolePermissions
                .Include(rp => rp.Permission)
                .AnyAsync(rp => rp.RoleId == roleId && rp.Permission.Code == PermissionCodes.WorkflowsScripting);

            hasScripting.Should().BeFalse(
                $"seeded role {roleId} must not have workflows.scripting (Administrator-only constraint)");
        }

        var adminHasScripting = await db.RolePermissions
            .Include(rp => rp.Permission)
            .AnyAsync(rp => rp.RoleId == SeedIds.AdministratorRoleId && rp.Permission.Code == PermissionCodes.WorkflowsScripting);
        adminHasScripting.Should().BeTrue("Administrator role must hold workflows.scripting");
    }

    [Fact]
    public async Task Create_WithCSharpScript_AsAdmin_Returns201()
    {
        var adminId = await SeedAdminAsync();
        TestAuthHandler.UserId = adminId;
        TestAuthHandler.ExcludedPermissions.Clear();

        var request = new CreateWorkflowRequest(
            Name: $"zzScripting_admin_create_{Guid.NewGuid():N}",
            Description: "positive: admin can create script workflow",
            DefinitionJson: ScriptingDefinitionJson,
            InputParametersJson: null,
            OutputParametersJson: null);

        var response = await client.PostAsJsonAsync("/api/workflows", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            "admin with workflows.scripting must be allowed to create CSharpScript workflow");
    }

    [Fact]
    public async Task Execute_PreExistingScriptWorkflow_AfterOwnerLosesScripting_Returns403_AndBlockDoesNotRun()
    {
        var ownerId = await SeedAutomationsManagerAsync();
        await SetScriptingAsync(ownerId, granted: true);
        TestAuthHandler.UserId = ownerId;
        TestAuthHandler.ExcludedPermissions.Clear();

        var createResponse = await client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(
            Name: $"zzScripting_exec_preexist_{Guid.NewGuid():N}",
            Description: "existing script workflow",
            DefinitionJson: ScriptingDefinitionJson,
            InputParametersJson: null,
            OutputParametersJson: null));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var workflow = await createResponse.Content.ReadCreatedWorkflowAsync();

        await SetScriptingAsync(ownerId, granted: false);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkflowsScripting);

        var executeResponse = await client.PostAsJsonAsync($"/api/workflows/{workflow!.Id}/execute", new { });

        executeResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await executeResponse.Content.ReadAsStringAsync();
        body.Should().NotContain(SentinelValue);
        scriptPlugin.Runs.Should().Be(0, "a denied start never reaches the block");
    }

    [Fact]
    public async Task RceScenario_CreateAndExecute_AsMgmtUser_BlockedAtCreate_SentinelAbsent()
    {
        var userId = await SeedAutomationsManagerAsync();
        TestAuthHandler.UserId = userId;
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkflowsScripting);

        var workflowName = $"zzScripting_sentinel_rce_{Guid.NewGuid():N}";
        var createRequest = new CreateWorkflowRequest(
            Name: workflowName,
            Description: "script that reaches an unpermitted capability",
            DefinitionJson: ScriptingDefinitionJson,
            InputParametersJson: null,
            OutputParametersJson: null);

        var createResponse = await client.PostAsJsonAsync("/api/workflows", createRequest);

        createResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "automations.manage without workflows.scripting must get 403 on create");

        var createBody = await createResponse.Content.ReadAsStringAsync();
        createBody.Should().NotContain(SentinelValue,
            "403 response must not leak the sentinel/secret value");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rowExists = await db.WorkflowStore().Workflows.AnyAsync(w => w.Name == workflowName);
        rowExists.Should().BeFalse("no workflow row must exist after 403");

        var auditEntry = await db.AuditEntries
            .Where(a => a.EventType == "workflow.scripting.denied" && a.UserId == userId)
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();

        auditEntry.Should().NotBeNull("a workflow.scripting.denied audit entry must be written on 403");
        auditEntry!.MetadataJson.Should().NotContain(SentinelValue,
            "audit entry metadata must not contain the sentinel value");
    }

    [Fact]
    public async Task Update_AddCSharpScript_AsMgmtUser_Returns403()
    {
        var userId = await SeedAutomationsManagerAsync();
        TestAuthHandler.UserId = userId;
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkflowsScripting);

        var createRequest = new CreateWorkflowRequest(
            Name: $"zzScripting_update_{Guid.NewGuid():N}",
            Description: null,
            DefinitionJson: NonScriptingDefinitionJson,
            InputParametersJson: null,
            OutputParametersJson: null);

        var createResponse = await client.PostAsJsonAsync("/api/workflows", createRequest);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created,
            "creating a non-scripting workflow must succeed");
        var workflow = await createResponse.Content.ReadCreatedWorkflowAsync();

        var updateRequest = new UpdateWorkflowRequest(
            Name: workflow!.Name,
            Description: null,
            DefinitionJson: ScriptingDefinitionJson,
            InputParametersJson: null,
            OutputParametersJson: null);

        var updateResponse = await client.PutAsJsonAsync($"/api/workflows/{workflow.Id}", updateRequest);

        updateResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "adding a CSharpScript node via update must be 403 for non-scripting user");

        var body = await updateResponse.Content.ReadAsStringAsync();
        body.Should().NotContain(SentinelValue);
    }

    [Fact]
    public async Task Import_WithCSharpScript_AsMgmtUser_Returns403()
    {
        var userId = await SeedAutomationsManagerAsync();
        TestAuthHandler.UserId = userId;
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkflowsScripting);

        var exportDto = new WorkflowExportDto(
            SchemaVersion: "1.0",
            ExportedAtUtc: DateTimeOffset.UtcNow,
            Name: $"zzScripting_import_{Guid.NewGuid():N}",
            Description: null,
            DefinitionJson: ScriptingDefinitionJson,
            InputParametersJson: null,
            OutputParametersJson: null);

        var importRequest = new WorkflowImportRequest(
            Definition: exportDto,
            OverrideName: null,
            FolderId: null,
            DeviceIdMapping: null,
            RoomIdMapping: null);

        var response = await client.PostAsJsonAsync("/api/workflows/import", importRequest);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "importing a workflow with CSharpScript must be 403 for non-scripting users");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(SentinelValue);
    }

    [Fact]
    public async Task CreateAndExecute_WithCSharpScript_AsAdmin_IsAdmittedAndReachesTheScriptNode()
    {
        var adminId = await SeedAdminAsync();
        TestAuthHandler.UserId = adminId;
        TestAuthHandler.ExcludedPermissions.Clear();

        var safeCode = """Output["result"] = "hello_from_admin_script";""";
        var safeDefinition = MakeScriptingDefinition(safeCode);

        var createRequest = new CreateWorkflowRequest(
            Name: $"zzScripting_admin_positive_{Guid.NewGuid():N}",
            Description: "positive: admin can use scripting",
            DefinitionJson: safeDefinition,
            InputParametersJson: null,
            OutputParametersJson: null);

        var createResponse = await client.PostAsJsonAsync("/api/workflows", createRequest);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created,
            "admin with workflows.scripting can create script workflow");

        var workflow = await createResponse.Content.ReadCreatedWorkflowAsync();

        var executeResponse = await client.PostAsJsonAsync($"/api/workflows/{workflow!.Id}/execute", new { });

        executeResponse.StatusCode.Should().Be(HttpStatusCode.OK, await executeResponse.Content.ReadAsStringAsync());
        (await RunErrorsAsync(workflow.Id)).Should().ContainSingle().Which.Should().Contain("runs in a pool",
            "an owner holding workflows.scripting is admitted and the run reaches the plugin's script node, "
            + "whose stand-in no pool serves");
    }

    [Fact]
    public async Task Execute_WithCSharpScript_WhileNoPluginProvidesTheBlock_Returns403NamingThePlugin_AndRunsNothing()
    {
        var adminId = await SeedAdminAsync();
        TestAuthHandler.UserId = adminId;
        TestAuthHandler.ExcludedPermissions.Clear();
        var createResponse = await client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(
            Name: $"zzScripting_plugin_missing_{Guid.NewGuid():N}",
            Description: null,
            DefinitionJson: MakeScriptingDefinition("""Output["x"] = 1;"""),
            InputParametersJson: null,
            OutputParametersJson: null));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var workflow = await createResponse.Content.ReadCreatedWorkflowAsync();

        scriptPlugin.Dispose();
        var executeResponse = await client.PostAsJsonAsync($"/api/workflows/{workflow!.Id}/execute", new { });

        executeResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var problem = JsonDocument.Parse(await executeResponse.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty(ReeveWorkflow.Core.Execution.WorkflowStartRefusedException.ProblemExtension).GetString().Should().Be(WorkflowScriptingSwitch.PluginMissingStartCode);
        problem.RootElement.GetProperty("detail").GetString().Should().Contain("csharp-script plugin").And.Contain("plugin catalogue");
        (await ExecutedNodesAsync(workflow.Id)).Should().BeEmpty();
    }

    private async Task<IReadOnlyList<string>> ExecutedNodesAsync(Guid workflowId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var executionIds = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .Where(log => log.WorkflowId == workflowId).Select(log => log.Id).ToListAsync();
        return await db.WorkflowStore().WorkflowExecutionSteps.AsNoTracking()
            .Where(step => executionIds.Contains(step.ExecutionLogId))
            .Select(step => step.NodeId).Distinct().ToListAsync();
    }

    [Fact]
    public async Task Create_WithCSharpScript_AsMgmtUser_WhileNoPluginProvidesTheBlock_StillReturns403()
    {
        scriptPlugin.Dispose();
        var userId = await SeedAutomationsManagerAsync();
        TestAuthHandler.UserId = userId;
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkflowsScripting);

        var response = await client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(
            Name: $"zzScripting_unregistered_{Guid.NewGuid():N}",
            Description: null,
            DefinitionJson: ScriptingDefinitionJson,
            InputParametersJson: null,
            OutputParametersJson: null));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the script block id needs workflows.scripting whether or not the plugin is installed yet");
    }

    [Theory]
    [InlineData("""{"nodes":[{"id":"s","blockTypeId":"CSharpScript","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""", true)]
    [InlineData("""{"nodes":[{"id":"s","blockTypeId":"csharpscript","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""", true)]
    [InlineData("""{"nodes":[{"id":"s","blockTypeId":"HttpRequest","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""", false)]
    [InlineData(SeededWorkflow.StartOnly, false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("invalid-json", false)]
    public void Registry_DetectsPrivilegedBlocks(string? definitionJson, bool expected)
    {
        using var scope = factory.Services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Automations.WorkflowBlockRegistry>();

        var result = registry.ContainsPrivilegedBlock(definitionJson);
        result.Should().Be(expected,
            $"the registry should return {expected} for definition: {definitionJson?.Substring(0, Math.Min(definitionJson?.Length ?? 0, 50))}");
    }

    [Fact]
    public void Registry_DetectsPrivilegedBlockInSubCanvas()
    {
        var nestedDefinition = """{"nodes":[{"id":"outer","blockTypeId":"TryCatch","position":{"x":0,"y":0},"subCanvases":{"try":{"nodes":[{"id":"inner","blockTypeId":"CSharpScript","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}},"configuration":{}}],"edges":[]}""";

        using var scope = factory.Services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Automations.WorkflowBlockRegistry>();

        var result = registry.ContainsPrivilegedBlock(nestedDefinition);
        result.Should().BeTrue("privileged blocks inside SubCanvases must be detected");
    }

    private async Task<IReadOnlyList<string?>> RunErrorsAsync(Guid workflowId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .Where(log => log.WorkflowId == workflowId).Select(log => log.ErrorMessage).ToListAsync();
    }
}
