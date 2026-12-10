using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.ObjectStorage;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintRepositoryServiceCatalogTests : IDisposable
{
    private const string PlainContent =
        """{"name":"x","definitionJson":"{\"nodes\":[],\"connections\":[]}"}""";

    private const string ContentWithRequiredInput =
        """{"name":"x","definitionJson":"{\"nodes\":[],\"connections\":[]}","inputs":[{"name":"threshold","label":"Threshold","required":true,"selector":{"type":"number"}}]}""";

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private readonly IObjectStorageProvider storage = TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly Guid userId = Guid.NewGuid();
    private readonly BlueprintRepository verified;
    private readonly BlueprintRepository community;
    private readonly BlueprintRepository disabled;

    public BlueprintRepositoryServiceCatalogTests()
    {
        verified = Repository("verified", BlueprintTrustLevel.Verified, enabled: true);
        community = Repository("community", BlueprintTrustLevel.Community, enabled: true);
        disabled = Repository("disabled", BlueprintTrustLevel.Verified, enabled: false);
        db.BlueprintRepositories.AddRange(verified, community, disabled);
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    private static BlueprintRepository Repository(string name, BlueprintTrustLevel trust, bool enabled) => new(
        Guid.NewGuid(), name, $"https://blueprints.example.com/{name}", "main", "/",
        "https://blueprints.example.com/raw/{branch}/{path}", enabled, trust, Guid.NewGuid(), DateTimeOffset.UnixEpoch);

    private BlueprintRepositoryService CreateService() => new(
        db: db, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: audit,
        clock: Substitute.For<ISystemClock>(), httpClientFactory: null!,
        bindingValidator: null!, options: null!, objectStorageProvider: storage, authorizationService: null!,
        hostPolicy: null!, credentialStore: null!, ssrfGuard: null!,
        blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
        scopeFactory: null!, changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(),
        indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(),
        capabilities: DeploymentCapabilities.All, blockRegistry: new WorkflowBlockRegistry([new CSharpScriptBlockFactory()], []),
        syncLocks: Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
        marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()),
        logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<BlueprintRepositoryService>.Instance);

    private static string Manifest(string id, string name, string? description = null, params string[] tags) =>
        JsonSerializer.Serialize(new
        {
            id,
            name,
            version = "2.0.0",
            file = $"{id}.json",
            checksum = "sha256:x",
            tags,
            author = "Ada",
            description,
            minPlatformVersion = "1.0.0",
        });

    private async Task<BlueprintCacheEntry> SeedEntryAsync(
        BlueprintRepository repository, string blueprintId, string? manifest, string? content = PlainContent, string version = "2.0.0")
    {
        var entry = new BlueprintCacheEntry(Guid.NewGuid(), repository.Id, blueprintId, version, "sha256:x", false, DateTimeOffset.UnixEpoch);
        db.BlueprintCacheEntries.Add(entry);
        await db.SaveChangesAsync();
        var cache = storage.ForCore("blueprint-cache");
        if (manifest is not null)
            await cache.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(manifest), options: null);
        if (content is not null)
            await cache.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(content), options: null);
        return entry;
    }

    private async Task<BlueprintInstallation> SeedInstallationAsync(
        BlueprintRepository repository, string blueprintId, string version, Guid installedBy, DateTimeOffset installedUtc,
        BlueprintInstallationStatus status = BlueprintInstallationStatus.Active, string bindings = "{}")
    {
        var installation = new BlueprintInstallation(
            Guid.NewGuid(), Guid.NewGuid(), repository.Id, blueprintId, version, null, installedUtc, installedBy,
            inputBindingsJson: bindings, status: status);
        db.BlueprintInstallations.Add(installation);
        await db.SaveChangesAsync();
        return installation;
    }

    private Task<IReadOnlyCollection<BlueprintSummaryDto>> ListAsync(
        string? tag = null, Guid? repoId = null, string? trust = null, string? search = null, Guid? currentUserId = null) =>
        CreateService().ListBlueprintsAsync(tag, repoId, trust, search, currentUserId);

    [Fact]
    public async Task The_list_holds_every_readable_blueprint_of_enabled_repositories_with_its_manifest()
    {
        await SeedEntryAsync(verified, "lights", Manifest("lights", "Lights", "Turns lights on", "Lighting", "evening"));
        await SeedEntryAsync(community, "heat", Manifest("heat", "Heat"));
        await SeedEntryAsync(disabled, "hidden", Manifest("hidden", "Hidden"));
        await SeedEntryAsync(verified, "no-manifest", manifest: null);
        await SeedEntryAsync(verified, "garbled", "{not json");
        await SeedEntryAsync(verified, "null-manifest", "null");

        var listed = await ListAsync();

        listed.Select(b => b.BlueprintId).Should().BeEquivalentTo(["lights", "heat"]);
        var lights = listed.Single(b => b.BlueprintId == "lights");
        lights.RepositoryId.Should().Be(verified.Id);
        lights.RepositoryName.Should().Be("verified");
        lights.TrustLevel.Should().Be("Verified");
        lights.Name.Should().Be("Lights");
        lights.Version.Should().Be("2.0.0");
        lights.Tags.Should().Equal("Lighting", "evening");
        lights.Author.Should().Be("Ada");
        lights.Description.Should().Be("Turns lights on");
        lights.InstalledVersion.Should().BeNull();
        lights.UpdateAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task The_list_filters_by_repository_trust_tag_and_search()
    {
        await SeedEntryAsync(verified, "lights", Manifest("lights", "Evening lights", "Dims the hall", "Lighting"));
        await SeedEntryAsync(verified, "alarm", Manifest("alarm", "Alarm", "Wakes the house up", "security"));
        await SeedEntryAsync(community, "heat", Manifest("heat", "Heat", null, "lighting"));

        (await ListAsync(repoId: community.Id)).Select(b => b.BlueprintId).Should().Equal("heat");
        (await ListAsync(trust: "community")).Select(b => b.BlueprintId).Should().Equal("heat");
        (await ListAsync(trust: "no-such-trust")).Should().HaveCount(3);
        (await ListAsync(tag: "LIGHTING")).Select(b => b.BlueprintId).Should().BeEquivalentTo(["lights", "heat"]);
        (await ListAsync(search: "EVENING")).Select(b => b.BlueprintId).Should().Equal("lights");
        (await ListAsync(search: "the HOUSE")).Select(b => b.BlueprintId).Should().Equal("alarm");
        (await ListAsync(search: "heat", tag: "security")).Should().BeEmpty();
        (await ListAsync(search: "   ", tag: " ")).Should().HaveCount(3);
    }

    [Fact]
    public async Task A_listed_blueprint_shows_the_latest_installation_of_the_current_user_or_of_anyone_without_one()
    {
        var other = Guid.NewGuid();
        await SeedEntryAsync(verified, "lights", Manifest("lights", "Lights"));
        await SeedEntryAsync(verified, "alarm", Manifest("alarm", "Alarm"));
        await SeedInstallationAsync(verified, "lights", "1.0.0", userId, DateTimeOffset.UnixEpoch.AddDays(2));
        await SeedInstallationAsync(verified, "lights", "2.0.0", userId, DateTimeOffset.UnixEpoch.AddDays(1));
        await SeedInstallationAsync(verified, "alarm", "2.0.0", other, DateTimeOffset.UnixEpoch.AddDays(3));
        await SeedInstallationAsync(verified, "lights", "0.5.0", other, DateTimeOffset.UnixEpoch.AddDays(3));

        var mine = await ListAsync(currentUserId: userId);
        var anyone = await ListAsync();

        mine.Single(b => b.BlueprintId == "lights").InstalledVersion.Should().Be("1.0.0");
        mine.Single(b => b.BlueprintId == "lights").UpdateAvailable.Should().BeTrue();
        mine.Single(b => b.BlueprintId == "alarm").InstalledVersion.Should().BeNull();
        anyone.Single(b => b.BlueprintId == "lights").InstalledVersion.Should().Be("0.5.0");
        anyone.Single(b => b.BlueprintId == "alarm").InstalledVersion.Should().Be("2.0.0");
        anyone.Single(b => b.BlueprintId == "alarm").UpdateAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task The_details_carry_the_manifest_content_inputs_scripts_and_the_users_installation()
    {
        const string content =
            """{"name":"x","definitionJson":"{\"nodes\":[{\"id\":\"n1\",\"type\":\"csharp-script\"}],\"connections\":[]}","inputs":[{"name":"threshold","label":"Threshold","required":true,"selector":{"type":"number"}}]}""";
        var scriptBlock = new CSharpScriptBlockFactory().BlockTypeId;
        await SeedEntryAsync(verified, "lights", Manifest("lights", "Lights", "Turns lights on", "Lighting"),
            content.Replace("csharp-script", scriptBlock, StringComparison.Ordinal));
        await SeedInstallationAsync(verified, "lights", "1.0.0", userId, DateTimeOffset.UnixEpoch);

        var details = await CreateService().GetBlueprintDetailsAsync(verified.Id, "lights", userId);

        details.BlueprintId.Should().Be("lights");
        details.RepositoryName.Should().Be("verified");
        details.TrustLevel.Should().Be("Verified");
        details.Name.Should().Be("Lights");
        details.MinPlatformVersion.Should().Be("1.0.0");
        details.Tags.Should().Equal("Lighting");
        details.InstalledVersion.Should().Be("1.0.0");
        details.UpdateAvailable.Should().BeTrue();
        details.HasCSharpScriptNodes.Should().BeTrue();
        details.ScriptNodeIds.Should().Equal("n1");
        JsonDocument.Parse(details.InputsSchemaJson!).RootElement[0].GetProperty("name").GetString().Should().Be("threshold");
        details.ContentJson.Should().Contain("definitionJson");
    }

    [Fact]
    public async Task The_details_of_a_blueprint_without_content_answer_an_empty_document_and_another_users_installation_is_not_shown()
    {
        await SeedEntryAsync(verified, "lights", Manifest("lights", "Lights"), content: null);
        await SeedInstallationAsync(verified, "lights", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        var details = await CreateService().GetBlueprintDetailsAsync(verified.Id, "lights", userId);

        details.ContentJson.Should().Be("{}");
        details.InputsSchemaJson.Should().BeNull();
        details.HasCSharpScriptNodes.Should().BeFalse();
        details.InstalledVersion.Should().BeNull();
        details.UpdateAvailable.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{not json")]
    public async Task The_details_of_a_blueprint_whose_manifest_cannot_be_read_are_not_found(string? manifest)
    {
        await SeedEntryAsync(verified, "lights", manifest);

        var act = () => CreateService().GetBlueprintDetailsAsync(verified.Id, "lights", userId);

        await act.Should().ThrowAsync<BlueprintNotFoundException>();
    }

    [Fact]
    public async Task The_details_of_an_unknown_blueprint_are_not_found()
    {
        var act = () => CreateService().GetBlueprintDetailsAsync(verified.Id, "nothing", userId);

        await act.Should().ThrowAsync<BlueprintNotFoundException>();
    }

    [Fact]
    public async Task A_user_reads_only_their_own_installations()
    {
        var mine = await SeedInstallationAsync(verified, "lights", "1.0.0", userId, DateTimeOffset.UnixEpoch, bindings: """{"a":1}""");
        var theirs = await SeedInstallationAsync(verified, "lights", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        var all = await CreateService().GetInstallationsAsync(userId);
        var one = await CreateService().GetInstallationAsync(userId, mine.Id);
        var act = () => CreateService().GetInstallationAsync(userId, theirs.Id);

        all.Select(i => i.Id).Should().Equal(mine.Id);
        one.BlueprintId.Should().Be("lights");
        one.RepositoryId.Should().Be(verified.Id);
        one.WorkflowId.Should().Be(mine.WorkflowId);
        one.InstalledVersion.Should().Be("1.0.0");
        one.InputBindingsJson.Should().Be("""{"a":1}""");
        one.Status.Should().Be("Active");
        one.InstalledByUserId.Should().Be(userId);
        await act.Should().ThrowAsync<BlueprintInstallationNotFoundException>();
    }

    [Fact]
    public async Task An_active_installation_has_no_binding_errors()
    {
        await SeedEntryAsync(verified, "lights", Manifest("lights", "Lights"), ContentWithRequiredInput);
        var installation = await SeedInstallationAsync(verified, "lights", "2.0.0", userId, DateTimeOffset.UnixEpoch);

        (await CreateService().GetBindingErrorsAsync(userId, Guid.Empty, installation.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_installation_in_binding_error_names_each_input_its_bindings_fail_without_a_home()
    {
        await SeedEntryAsync(verified, "lights", Manifest("lights", "Lights"), ContentWithRequiredInput);
        var installation = await SeedInstallationAsync(
            verified, "lights", "2.0.0", userId, DateTimeOffset.UnixEpoch, BlueprintInstallationStatus.BindingError);

        var errors = await CreateService().GetBindingErrorsAsync(userId, Guid.Empty, installation.Id);

        errors.Should().ContainSingle().Which.InputName.Should().Be("threshold");
    }

    [Fact]
    public async Task An_installation_in_binding_error_whose_blueprint_left_the_catalogue_says_it_is_missing()
    {
        var installation = await SeedInstallationAsync(
            verified, "gone", "2.0.0", userId, DateTimeOffset.UnixEpoch, BlueprintInstallationStatus.BindingError);

        var errors = await CreateService().GetBindingErrorsAsync(userId, Guid.Empty, installation.Id);

        errors.Should().Equal(new BindingValidationError("*", "blueprint.missing"));
    }

    [Fact]
    public async Task Another_users_binding_errors_are_not_found()
    {
        var installation = await SeedInstallationAsync(
            verified, "lights", "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch, BlueprintInstallationStatus.BindingError);

        var act = () => CreateService().GetBindingErrorsAsync(userId, Guid.Empty, installation.Id);

        await act.Should().ThrowAsync<BlueprintInstallationNotFoundException>();
    }

    [Fact]
    public async Task A_binding_error_found_by_the_validation_pass_is_audited_after_it_is_saved_with_the_first_offending_input()
    {
        await SeedEntryAsync(verified, "lights", Manifest("lights", "Lights"), ContentWithRequiredInput);
        await SeedEntryAsync(verified, "plain", Manifest("plain", "Plain"));
        var installation = await SeedInstallationAsync(verified, "lights", "2.0.0", userId, DateTimeOffset.UnixEpoch);
        await SeedInstallationAsync(verified, "plain", "2.0.0", userId, DateTimeOffset.UnixEpoch);
        var statusWhenAudited = new List<BlueprintInstallationStatus>();
        var audited = new List<AuditEntry>();
        audit.WriteAsync(Arg.Do<AuditEntry>(entry =>
        {
            audited.Add(entry);
            statusWhenAudited.Add(db.BlueprintInstallations.AsNoTracking().Single(i => i.Id == installation.Id).Status);
        }), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        await CreateService().ValidateAllInstallationsAsync(userId, Guid.Empty);

        var entry = audited.Should().ContainSingle().Subject;
        entry.ActorUserId.Should().Be(userId);
        entry.Action.Should().Be("blueprint.installation.binding-error-detected");
        entry.EntityType.Should().Be("BlueprintInstallation");
        entry.EntityId.Should().Be(installation.Id);
        JsonSerializer.Serialize(entry.Metadata).Should().Be(
            """{"BlueprintId":"lights","offendingInput":"threshold","errorCode":"input.required"}""");
        statusWhenAudited.Should().Equal(BlueprintInstallationStatus.BindingError);
    }
}
