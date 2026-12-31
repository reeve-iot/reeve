using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.IntegrationTests.Automations;
using Reeve.Infrastructure.Persistence;
using Xunit;
using static Reeve.Infrastructure.IntegrationTests.Automations.ImportSecretsRig;
using Updates = Reeve.Infrastructure.IntegrationTests.Blueprints.BlueprintRepositoryServiceUpdateRepairTests;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

[Collection("InfrastructureIntegration")]
public sealed class BlueprintImportSecretsTests
{
    private static DroppedWorkflowSecretResponse Site(string key, string reason) =>
        new(string.Empty, "http1", "Headers", key, null, reason);

    private static string Content(Dictionary<string, string> headers) => JsonSerializer.Serialize(new
    {
        schemaVersion = "1",
        exportedAtUtc = "2026-05-01T00:00:00+00:00",
        name = "Secret Blueprint",
        description = (string?)null,
        definitionJson = HttpDefinition(headers),
        inputParametersJson = (string?)null,
        outputParametersJson = (string?)null,
        inputs = Array.Empty<object>(),
    });

    private static WorkflowBlockRegistry Blocks() => new([new SsrfGuardedHttpRequestBlockFactory()], [], true);

    private static async Task<Dictionary<string, string>?> HeadersOfAsync(ReeveDbContext db, Guid workflowId)
    {
        db.ClearBoth();
        var text = await db.WorkflowStore().WorkflowVersions.AsNoTracking()
            .Where(v => v.WorkflowId == workflowId).OrderByDescending(v => v.VersionNumber).Select(v => v.DefinitionJson).FirstAsync();
        return HeadersOf(text);
    }

    private static async Task<(Reeve.Contracts.InstallBlueprintResponse Answer, Dictionary<string, string>? Headers)> InstallAsync(
        string database, Dictionary<string, string> templateHeaders, SecretPolicy policy)
    {
        using var db = await Reeve.Infrastructure.IntegrationTests.TestDbContextFactory.CreateAsync(database);
        using var storageDb = Updates.OpenSecondContext(db);
        var provider = Updates.BuildProvider(storageDb);
        var repo = await Updates.SeedRepositoryAsync(db);
        await Updates.SeedCacheEntryAsync(db, provider, repo.Id, "secret-bp", "1.0.0", Content(templateHeaders));
        var service = Updates.BuildService(db, provider, blocks: Blocks(), codec: new TestCodec(policy));

        var answer = await service.InstallBlueprintAsync(
            Updates.OwnerUserId, Guid.Empty, repo.Id, "secret-bp",
            new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?>(), NewName: null, FolderId: null),
            approveScripts: false);
        return (answer, await HeadersOfAsync(db, answer.WorkflowId));
    }

    [Fact]
    public async Task An_install_leaves_out_a_masked_and_a_foreign_protected_header_and_reports_them()
    {
        var (answer, headers) = await InstallAsync(nameof(An_install_leaves_out_a_masked_and_a_foreign_protected_header_and_reports_them),
            new() { ["Authorization"] = "***", ["X-Token"] = "enc:minted-for-another-workflow", ["X-Plain"] = "yes" }, new SecretPolicy());

        answer.DroppedSecrets.Should().BeEquivalentTo([Site("Authorization", "masked"), Site("X-Token", "foreign-protected")]);
        answer.VersionPublished.Should().BeTrue();
        headers.Should().Equal(new Dictionary<string, string> { ["X-Plain"] = "yes" });
    }

    [Fact]
    public async Task An_install_reports_a_reference_the_installing_user_may_not_bind_and_a_name_rule_value_the_host_will_not_protect()
    {
        var (answer, headers) = await InstallAsync(nameof(An_install_reports_a_reference_the_installing_user_may_not_bind_and_a_name_rule_value_the_host_will_not_protect),
            new() { ["X-Ref"] = Reference, ["Authorization"] = "Bearer template-token" }, new SecretPolicy(MayBind: false, ProtectRefuses: true));

        answer.DroppedSecrets.Should().BeEquivalentTo([
            Site("X-Ref", "reference-refused: " + TestCodec.RefusedBind),
            Site("Authorization", "protect-refused: " + TestCodec.RefusedProtect)]);
        headers.Should().BeEmpty("both entries were left out");
    }

    [Fact]
    public async Task An_install_protects_a_name_rule_value_for_the_new_workflow_and_reports_nothing()
    {
        var (answer, headers) = await InstallAsync(nameof(An_install_protects_a_name_rule_value_for_the_new_workflow_and_reports_nothing),
            new() { ["Authorization"] = "Bearer template-token", ["X-Ref"] = Reference }, new SecretPolicy());

        answer.DroppedSecrets.Should().BeEmpty();
        headers!["Authorization"].Should().StartWith("enc:" + answer.WorkflowId.ToString("N")).And.NotContain("template-token");
        headers["X-Ref"].Should().Be(Reference);
    }

    [Fact]
    public async Task A_rollback_is_an_edit_and_refuses_a_masked_header_the_workflow_does_not_hold()
    {
        using var db = await Reeve.Infrastructure.IntegrationTests.TestDbContextFactory.CreateAsync("blueprint_rollback_masked_header");
        using var storageDb = Updates.OpenSecondContext(db);
        var provider = Updates.BuildProvider(storageDb);
        var repo = await Updates.SeedRepositoryAsync(db);
        var content = Content(new() { ["Authorization"] = "***", ["X-Plain"] = "yes" });
        await Updates.SeedCacheEntryAsync(db, provider, repo.Id, "secret-bp", "1.0.0", content);
        var service = Updates.BuildService(db, provider, blocks: Blocks(), codec: new TestCodec(new SecretPolicy()));
        var installed = await service.InstallBlueprintAsync(
            Updates.OwnerUserId, Guid.Empty, repo.Id, "secret-bp",
            new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?>(), NewName: null, FolderId: null),
            approveScripts: false);
        var stored = new BlueprintInstall(
            Guid.NewGuid(), repo.Id, "secret-bp", "1.0.0", DateTimeOffset.UtcNow, Updates.OwnerUserId);
        db.BlueprintInstalls.Add(stored);
        await db.SaveChangesAsync();
        await provider.ForCore("blueprint-marketplace").PutBytesAsync(
            stored.ObjectStorageKey,
            JsonSerializer.SerializeToUtf8Bytes(new { ContentSnapshotJson = content, InputBindingsJson = "{}" }),
            options: null);
        db.ClearBoth();

        var act = () => service.RollbackInstallationAsync(
            Updates.OwnerUserId, Guid.Empty, repo.Id, "secret-bp", new BlueprintRollbackRequest("1.0.0"));

        await act.Should().ThrowAsync<WorkflowSaveRefusedException>();
        (await HeadersOfAsync(db, installed.WorkflowId)).Should().Equal(new Dictionary<string, string> { ["X-Plain"] = "yes" });
    }
}
