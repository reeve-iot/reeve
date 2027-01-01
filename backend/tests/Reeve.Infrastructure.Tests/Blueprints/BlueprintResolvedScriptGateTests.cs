using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.ObjectStorage;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintResolvedScriptGateTests : IDisposable
{
    private const string BlueprintId = "kind-bp";
    private const string PluginShellBlock = "acme.shell";

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);
    private readonly IObjectStorageProvider storage = TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());
    private readonly Guid repoId = Guid.NewGuid();

    public void Dispose() => db.Dispose();

    private static IAuthorizationService MayScript()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>([PermissionCodes.WorkflowsScripting]));
        return authorization;
    }

    private static WorkflowBlockRegistry Blocks()
    {
        var shell = SubstituteBlockFactory.Create();
        shell.BlockTypeId.Returns(PluginShellBlock);
        shell.DisplayName.Returns("Shell");
        shell.IsPrivileged.Returns(true);
        return ScriptPluginBlockFactory.RegistryWith(shell);
    }

    private BlueprintRepositoryService Service() => new(
        db: db, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: Substitute.For<IAuditWriter>(),
        clock: Substitute.For<ISystemClock>(), httpClientFactory: null!,
        bindingValidator: null!, options: Options.Create(new BlueprintsOptions()), objectStorageProvider: storage,
        authorizationService: MayScript(), hostPolicy: null!, credentialStore: null!, ssrfGuard: null!,
        blockedEgressRecorder: null!, scopeFactory: null!,
        indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(), capabilities: DeploymentCapabilities.All,
        blockRegistry: Blocks(), repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);

    private BlueprintRepositoryService ServiceThatRenders()
    {
        var clock = Substitute.For<ISystemClock>();
        var blocks = Blocks();
        var workflows = new WorkflowService(
            db, db.WorkflowStore(), WorkflowContextForTests.EditorInHostTransactionFor(db, blocks, clock),
            WorkflowContextForTests.CatalogOver(db, blocks), clock, blocks,
            Substitute.For<IAuditWriter>(), Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(),
            Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null),
            DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db));
        return new(
            db: db, workflowDb: db.WorkflowStore(), modelRevalidator: null!, workflowTransaction: null!, workflowService: workflows,
            draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: Substitute.For<IAuditWriter>(),
            clock: clock, httpClientFactory: null!,
            bindingValidator: null!, options: Options.Create(new BlueprintsOptions()), objectStorageProvider: storage,
            authorizationService: MayScript(), hostPolicy: null!, credentialStore: null!, ssrfGuard: null!,
            blockedEgressRecorder: null!, scopeFactory: null!,
            indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(), capabilities: DeploymentCapabilities.All,
            blockRegistry: blocks, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);
    }

    private async Task<Guid> InstalledAsync(Guid userId, string bindingsJson)
    {
        var installation = new BlueprintInstallation(Guid.NewGuid(), Guid.NewGuid(), repoId, BlueprintId, "0.9.0", null,
            DateTimeOffset.UnixEpoch, userId, inputBindingsJson: bindingsJson);
        db.BlueprintInstallations.Add(installation);
        await db.SaveChangesAsync();
        return installation.Id;
    }

    private static string KindDefinition(string blockTypeId) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "chosen", blockTypeId, position = new { x = 100, y = 0 }, configuration = new { Code = "return 1;" } },
        },
        edges = new[] { new { id = "e1", sourceNodeId = "start", targetNodeId = "chosen", mappings = new { } } },
    });

    private static string Content(string definitionJson) => JsonSerializer.Serialize(new
    {
        schemaVersion = "1",
        exportedAtUtc = "2026-05-01T00:00:00+00:00",
        name = "Kind",
        description = (string?)null,
        definitionJson,
        inputs = new object[]
        {
            new { name = "dev", label = "Device", required = false, selector = new { type = "device" } },
            new { name = "kind", label = "Kind", required = false, selector = new { type = "capability", deviceInputName = "dev" } },
        },
    });

    private async Task SeedAsync(string contentJson)
    {
        db.BlueprintRepositories.Add(new BlueprintRepository(
            repoId, "community", "https://github.com/acme/community", "main", "/", null, true,
            BlueprintTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        var entry = new BlueprintCacheEntry(Guid.NewGuid(), repoId, BlueprintId, "1.0.0", "sha256-abc", false, DateTimeOffset.UnixEpoch);
        db.BlueprintCacheEntries.Add(entry);
        await db.SaveChangesAsync();

        var cache = storage.ForCore("blueprint-cache");
        var manifest = JsonSerializer.Serialize(new { id = BlueprintId, name = "Kind", version = "1.0.0", file = "kind-bp.json", checksum = "abc" });
        await cache.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(manifest), options: null);
        await cache.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(contentJson), options: null);
    }

    private Task<InstallBlueprintResponse> InstallAsync(string boundKind) => Service().InstallBlueprintAsync(
        Guid.NewGuid(), Guid.Empty, repoId, BlueprintId,
        new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?> { ["kind"] = boundKind }, null, null),
        approveScripts: false);

    [Theory]
    [InlineData("CSharpScript")]
    [InlineData(PluginShellBlock)]
    public async Task An_install_whose_input_resolves_a_block_type_to_a_privileged_block_needs_approval_naming_that_node(string boundKind)
    {
        await SeedAsync(Content(KindDefinition("{{input.kind}}")));

        var install = () => InstallAsync(boundKind);

        (await install.Should().ThrowAsync<BlueprintCSharpScriptApprovalRequiredException>())
            .Which.ScriptNodeIds.Should().Contain("chosen");
    }

    [Fact]
    public async Task A_plugin_contributed_privileged_block_in_the_template_needs_approval_naming_that_node()
    {
        await SeedAsync(Content(KindDefinition(PluginShellBlock)));

        var install = () => InstallAsync("Toggle");

        (await install.Should().ThrowAsync<BlueprintCSharpScriptApprovalRequiredException>())
            .Which.ScriptNodeIds.Should().Contain("chosen");
    }

    [Fact]
    public async Task An_update_whose_kept_input_resolves_a_block_type_to_a_script_needs_approval_naming_that_node()
    {
        await SeedAsync(Content(KindDefinition("{{input.kind}}")));
        var userId = Guid.NewGuid();
        var installationId = await InstalledAsync(userId, """{"kind":"CSharpScript"}""");

        var update = () => ServiceThatRenders().UpdateInstallationAsync(userId, Guid.Empty, installationId);

        (await update.Should().ThrowAsync<BlueprintCSharpScriptApprovalRequiredException>())
            .Which.ScriptNodeIds.Should().Contain("chosen");
    }

    [Fact]
    public async Task A_repair_whose_new_input_resolves_a_block_type_to_a_script_needs_approval_naming_that_node()
    {
        await SeedAsync(Content(KindDefinition("{{input.kind}}")));
        var userId = Guid.NewGuid();
        var installationId = await InstalledAsync(userId, """{"kind":"Toggle"}""");

        var repair = () => ServiceThatRenders().RepairInstallationAsync(userId, Guid.Empty, installationId,
            new RepairInstallationRequest(new Dictionary<string, object?> { ["kind"] = "CSharpScript" }));

        (await repair.Should().ThrowAsync<BlueprintCSharpScriptApprovalRequiredException>())
            .Which.ScriptNodeIds.Should().Contain("chosen");
    }

    [Fact]
    public async Task A_rollback_whose_supplied_input_resolves_a_block_type_to_a_script_needs_approval_naming_that_node()
    {
        await SeedAsync(Content(KindDefinition("{{input.kind}}")));
        var userId = Guid.NewGuid();
        var installationId = await InstalledAsync(userId, """{"kind":"Toggle"}""");
        var stored = new BlueprintInstall(
            Guid.NewGuid(), repoId, BlueprintId, "0.5.0", DateTimeOffset.UnixEpoch, userId);
        db.BlueprintInstalls.Add(stored);
        await db.SaveChangesAsync();
        await storage.ForCore("blueprint-marketplace").PutBytesAsync(
            stored.ObjectStorageKey,
            JsonSerializer.SerializeToUtf8Bytes(
                new MarketplaceInstallSnapshot(Content(KindDefinition("{{input.kind}}")), "{}")),
            options: null);

        var rollback = () => ServiceThatRenders().RollbackInstallationAsync(userId, Guid.Empty, repoId, BlueprintId,
            new BlueprintRollbackRequest(
                "0.5.0", installationId,
                new Dictionary<string, object?> { ["kind"] = JsonSerializer.SerializeToElement("CSharpScript") }));

        (await rollback.Should().ThrowAsync<BlueprintCSharpScriptApprovalRequiredException>())
            .Which.ScriptNodeIds.Should().Contain("chosen");
    }

    private static string UndecodableDefinition() =>
        """{"nodes":[{"id":"odd","blockTypeId":"\uD800","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""";

    [Fact]
    public async Task An_install_of_a_definition_whose_block_type_cannot_be_decoded_is_refused_as_an_invalid_blueprint()
    {
        await SeedAsync(Content(UndecodableDefinition()));

        var install = () => InstallAsync("Toggle");

        await install.Should().ThrowAsync<InvalidBlueprintManifestException>();
    }

    [Fact]
    public async Task The_details_of_a_definition_whose_block_type_cannot_be_decoded_are_answered()
    {
        await SeedAsync(Content(UndecodableDefinition()));

        var details = await Service().GetBlueprintDetailsAsync(repoId, BlueprintId, currentUserId: null);

        details.HasCSharpScriptNodes.Should().BeFalse();
    }
}
