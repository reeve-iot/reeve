using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Testing;

using Reeve.Workloads.Domain.Network;
using Reeve.Workloads.Domain;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkloadNetworkParameterReseedApiTests : IAsyncLifetime
{
    private const string WorkloadId = "adapter";
    private const string AttachmentName = "iot-macvlan";
    private const string SecondAttachmentName = "iot-macvlan-b";
    private const string UserNamespaceParameter = "security.userNamespace";
    private const string WasmAssetName = "workflow-block-hello.wasm";

    private const string DeclaredParameter = "logLevel";

    private readonly string pluginTypeId = $"reseed-hello-world-{Guid.NewGuid():N}";

    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public WorkloadNetworkParameterReseedApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public ValueTask InitializeAsync() => new ValueTask(factory.ResetDatabaseAsync());

    public ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.GitHubHttpResponder = null;
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_submission_omitting_both_reserved_network_keys_re_resolves_to_the_stored_coherent_pair()
    {
        var repoId = await ArrangeOperatorNetworkInstallAsync("octocat/reseed-both-omitted");

        var response = await InstallAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "info",
        });

        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(
            "re-seeded as a COHERENT PAIR the backstop's own output can never trip the network-posture check — a mode-only re-seed would "
            + "compose operatorNetwork with an empty attachment list and make this update permanently unfixable: "
            + body);
        body.Should().NotContain(PluginRepositoryService.WorkloadParameterValueInvalidReason,
            "the network-posture check must not fire on the backstop's own output");

        var stored = await ReadStoredParametersAsync();
        stored[WorkloadNetworkAttachmentGrammar.NetworkModeParameter]
            .Should().Be(WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
                "the stored MODE is retained — not re-resolved to the mapped author declaration (hostNetwork), which "
                + "would bring the workload back host-networked");
        stored[WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter]
            .Should().Be(AttachmentName,
                "…and the stored ATTACHMENT SET with it, from the SAME stored pair, so the two are coherent");
        stored[DeclaredParameter].Should().Be("info",
            "the rest of the submission still lands verbatim — the backstop fills gaps, it does not override");
    }

    [Fact]
    public async Task An_update_that_carries_a_replica_count_is_refused_and_stores_nothing()
    {
        var repoId = await ArrangeOperatorNetworkInstallAsync("octocat/reseed-replicas");
        var before = await ReadStoredParametersAsync();

        var response = await InstallAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "info",
            ["workload.replicas"] = "2",
        });

        response.IsSuccessStatusCode.Should().BeFalse();
        (await response.Content.ReadAsStringAsync()).Should().Contain(NotOfferedWorkloadSurface.NotOfferedCode);
        (await ReadStoredParametersAsync()).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_submission_omitting_only_the_mode_retains_the_stored_mode()
    {
        var repoId = await ArrangeOperatorNetworkInstallAsync("octocat/reseed-mode-only");

        var response = await InstallAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "info",
            [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = SecondAttachmentName,
        });

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());

        var stored = await ReadStoredParametersAsync();
        stored[WorkloadNetworkAttachmentGrammar.NetworkModeParameter]
            .Should().Be(WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
                "the omitted MODE is re-seeded from the stored value, never from the author declaration");
        stored[WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter]
            .Should().Be(SecondAttachmentName,
                "an EXPLICIT submitted value always wins — the backstop re-seeds per key, so re-seeding the mode "
                + "does not drag the stale attachment set back with it");
    }

    [Fact]
    public async Task A_submission_omitting_only_the_attachment_set_retains_the_stored_attachment_set()
    {
        var repoId = await ArrangeOperatorNetworkInstallAsync("octocat/reseed-attachments-only");

        var response = await InstallAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "info",
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] =
                WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
        });

        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(
            "with the attachment set re-seeded there is something to attach to; without the backstop this exact "
            + "submission is the hard failure: " + body);

        var stored = await ReadStoredParametersAsync();
        stored[WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter]
            .Should().Be(AttachmentName, "the omitted ATTACHMENT SET is re-seeded from the stored value");
        stored[WorkloadNetworkAttachmentGrammar.NetworkModeParameter]
            .Should().Be(WorkloadNetworkAttachmentGrammar.OperatorNetworkMode);
    }

    [Fact]
    public async Task An_explicit_cluster_mode_does_change_the_stored_mode_and_is_a_narrowing()
    {
        var repoId = await ArrangeOperatorNetworkInstallAsync("octocat/explicit-downgrade");
        var before = await ReadRecordedProfileAsync(repoId);
        before.NetworkMode.Should().Be(WorkloadNetworkMode.OperatorNetwork, "arrange sanity: the operator's choice");

        var response = await InstallAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "info",
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.ClusterMode,
        });

        response.IsSuccessStatusCode.Should().BeTrue(
            "a leftover attachment value in cluster mode is NORMALIZED away, never rejected — rejecting it "
            + "would dead-end the install on a field the wizard does not render there: "
            + await response.Content.ReadAsStringAsync());

        var stored = await ReadStoredParametersAsync();
        stored[WorkloadNetworkAttachmentGrammar.NetworkModeParameter]
            .Should().Be(WorkloadNetworkAttachmentGrammar.ClusterMode,
                "an EXPLICIT submitted value always wins — a backstop that re-seeded over it would make the "
                + "operator's network posture unchangeable, and the reconcile would then park the workload with no way out");

        var after = await ReadRecordedProfileAsync(repoId);
        after.NetworkMode.Should().Be(WorkloadNetworkMode.Cluster,
            "the RECORDED profile follows the explicit choice, so Allows() compares against what was actually chosen");
        after.HostNetwork.Should().BeFalse("the companion boolean follows the resolved mode");

        var diff = WorkloadPrivilegeRequirements.Compare(before, after);
        diff.Security.Should().Be(RequirementChangeKind.Narrowing,
            "any move TO cluster is a Narrowing — an Escalation verdict here would park the safest transition "
            + "there is, and an Unchanged one would mean the downgrade never reached the profile at all");
        diff.NarrowedFields.Should().ContainSingle(f => f.Contains(nameof(WorkloadPrivilegeRequirements.NetworkMode), StringComparison.Ordinal),
            "the mode line is filed under narrowed, in the file's PascalCase formatted-sentence convention");
        diff.EscalatedFields.Should().BeEmpty();
        diff.NarrowedFields.Should().NotContain(f => f.Contains(nameof(WorkloadPrivilegeRequirements.HostNetwork), StringComparison.Ordinal),
            "the companion-boolean suppression: the mode subsumes HostNetwork, so a second line would make the "
            + "rendered park reason contradict itself");
    }

    [Fact]
    public async Task An_instance_with_no_stored_network_posture_is_not_re_seeded_from_the_author_default()
    {
        var repoId = await SeedReleaseAsync("octocat/no-stored-posture");
        await ArrangeInstalledInstanceAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "debug",
        });

        var arranged = await ReadStoredParametersAsync();
        arranged.Should().NotContainKey(WorkloadNetworkAttachmentGrammar.NetworkModeParameter,
            "arrange sanity: an unexpressed posture stores nothing — the resolver's synthesized default is not an "
            + "operator value and is never persisted as one");

        (await InstallAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "info",
        })).IsSuccessStatusCode.Should().BeTrue();

        var stored = await ReadStoredParametersAsync();
        stored.Should().NotContainKey(WorkloadNetworkAttachmentGrammar.NetworkModeParameter,
            "the backstop re-seeds from what was STORED and never from the author declaration");
        stored.Should().NotContainKey(WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter);
        stored[DeclaredParameter].Should().Be("info");
    }

    [Fact]
    public async Task An_omitted_user_namespace_is_reseeded_when_both_network_keys_are_submitted()
    {
        var repoId = await SeedReleaseAsync("octocat/reseed-user-namespace", declareUserNamespace: true);
        await ArrangeInstalledInstanceAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "debug",
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.HostNetworkMode,
            [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = "",
            [UserNamespaceParameter] = "true",
        });

        var response = await InstallAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "info",
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.HostNetworkMode,
            [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = "",
        });

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await ReadStoredParametersAsync())[UserNamespaceParameter].Should().Be("true");
    }

    [Fact]
    public async Task Targeted_update_changes_only_newer_instance_and_reseeds_its_omitted_parameters()
    {
        var repoId = await SeedReleaseAsync("octocat/targeted-reseed", declareUserNamespace: true);
        await ArrangeInstalledInstanceAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "a-level",
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
            [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = AttachmentName,
            [UserNamespaceParameter] = "false",
        });
        var a = await FindInstanceAsync("Reseed Instance");
        var createB = await factory.CreateInstanceAfterInstallAsync(pluginTypeId, "Instance B",
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [DeclaredParameter] = "b-level",
                [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
                [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = SecondAttachmentName,
                [UserNamespaceParameter] = "true",
            });
        createB.StatusCode.Should().Be(HttpStatusCode.Created, await createB.Content.ReadAsStringAsync());
        var b = await FindInstanceAsync("Instance B");
        await SetInstanceOrderAsync(a, b);
        await factory.AddPluginConfigAsync(a, new Dictionary<string, string> { ["endpoint"] = "a-config" });
        await factory.AddPluginConfigAsync(b, new Dictionary<string, string> { ["endpoint"] = "b-config" });

        var targeted = await PostUpdateAsync(repoId, new InstallPluginFromRepositoryRequest("1.0.0", "Instance B",
            AcknowledgedAnomalies: new[] { "unsigned_install" }, Config: new Dictionary<string, string> { ["endpoint"] = "b-updated" },
            WorkloadConsentAcknowledged: true,
            DeploymentParameters: new Dictionary<string, string?>
            {
                [DeclaredParameter] = "b-updated-level",
                [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
            }, InstanceId: b));
        targeted.StatusCode.Should().Be(HttpStatusCode.Created, await targeted.Content.ReadAsStringAsync());
        (await ReadStoredParametersAsync(a))[DeclaredParameter].Should().Be("a-level");
        var bParameters = await ReadStoredParametersAsync(b);
        bParameters[DeclaredParameter].Should().Be("b-updated-level");
        bParameters[WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter].Should().Be(SecondAttachmentName);
        bParameters[UserNamespaceParameter].Should().Be("true");
        await AssertConfigAsync(a, "a-config");
        await AssertConfigAsync(b, "b-updated");

        var unnamed = await PostUpdateAsync(repoId, new InstallPluginFromRepositoryRequest("1.0.0", "Unnamed",
            AcknowledgedAnomalies: new[] { "unsigned_install" }, WorkloadConsentAcknowledged: true,
            DeploymentParameters: new Dictionary<string, string?> { [DeclaredParameter] = "unnamed" }));
        unnamed.StatusCode.Should().Be(HttpStatusCode.BadRequest, await unnamed.Content.ReadAsStringAsync());
        using (var body = JsonDocument.Parse(await unnamed.Content.ReadAsStringAsync()))
            body.RootElement.GetProperty("errorCode").GetString().Should().Be("instance_not_named");
        (await ReadStoredParametersAsync(a))[DeclaredParameter].Should().Be("a-level");
        (await ReadStoredParametersAsync(b))[DeclaredParameter].Should().Be("b-updated-level");
    }

    [Fact]
    public async Task Targeted_update_rejects_unknown_and_foreign_instance_ids()
    {
        var repoId = await SeedReleaseAsync("octocat/target-id-validation");
        await ArrangeInstalledInstanceAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal) { [DeclaredParameter] = "debug" });
        var a = await FindInstanceAsync("Reseed Instance");
        var foreignType = $"foreign-{Guid.NewGuid():N}";
        var foreignId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstances.Add(new PluginInstance(foreignId, foreignType, "Foreign", false, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }
        foreach (var id in new[] { Guid.NewGuid(), foreignId })
        {
            var response = await PostUpdateAsync(repoId, new InstallPluginFromRepositoryRequest("1.0.0", "Bad target",
                AcknowledgedAnomalies: new[] { "unsigned_install" }, WorkloadConsentAcknowledged: true,
                Config: new Dictionary<string, string> { ["endpoint"] = "hijack" },
                DeploymentParameters: new Dictionary<string, string?> { [DeclaredParameter] = "hijack" }, InstanceId: id));
            response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            body.RootElement.GetProperty("errorCode").GetString().Should().Be("instance_not_found");
        }
        (await ReadStoredParametersAsync(a))[DeclaredParameter].Should().Be("debug");
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await verifyDb.IntegrationSettings.AsNoTracking().AnyAsync(s => s.IntegrationKey == foreignId.ToString("N")))
            .Should().BeFalse();
    }

    [Fact]
    public async Task Orchestrated_update_targets_newer_instance_and_keeps_its_operator_parameters_on_intent()
    {
        var repoId = await SeedReleaseAsync("octocat/targeted-intent", declareUserNamespace: true);
        await ArrangeInstalledInstanceAsync(repoId, Parameters("a-level", AttachmentName, "false"), enabled: true);
        var a = await FindInstanceAsync("Reseed Instance");
        var b = await CreateSecondInstanceAsync(Parameters("b-level", SecondAttachmentName, "true"), enabled: true);
        await SetInstanceOrderAsync(a, b);
        await SeedSecondReleaseAsync(repoId, declareUserNamespace: true);

        var response = await PostUpdateAsync(repoId, UpdateRequest("1.1.0", "b-next", b));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<InstallPluginFromRepositoryResponse>();
        result!.WorkloadUpdateIntentId.Should().NotBeNull();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var intent = await db.Workloads().Set<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadUpdateIntent>()
            .AsNoTracking().SingleAsync(i => i.Id == result.WorkloadUpdateIntentId);
        intent.GroupInstanceId.Should().Be(b);
        var submitted = intent.ReadOperatorParameters()!;
        submitted[DeclaredParameter].Should().Be("b-next");
        submitted[WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter].Should().Be(SecondAttachmentName);
        submitted[UserNamespaceParameter].Should().Be("true");
        var other = await db.Workloads().Set<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadUpdateIntent>()
            .AsNoTracking().SingleAsync(i => i.GroupInstanceId == a);
        (other.ReadOperatorParameters()?.Values ?? Array.Empty<string?>()).Should().NotContain("b-next");
        (await ReadStoredParametersAsync(a))[DeclaredParameter].Should().Be("a-level");
    }

    [Fact]
    public async Task Update_interception_uses_any_instances_workload_count_not_the_target_count()
    {
        var repoId = await SeedReleaseAsync("octocat/target-without-workload", declareUserNamespace: true);
        await ArrangeInstalledInstanceAsync(repoId, Parameters("a-level", AttachmentName, "false"), enabled: true);
        var a = await FindInstanceAsync("Reseed Instance");
        var b = await CreateSecondInstanceAsync(Parameters("b-level", SecondAttachmentName, "true"), enabled: true);
        await SetInstanceOrderAsync(a, b);
        await SeedSecondReleaseAsync(repoId, declareUserNamespace: true);

        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Workloads()
                .WorkloadInstances.Where(row => row.GroupInstanceId == b).ExecuteDeleteAsync();
        }
        var response = await PostUpdateAsync(repoId, UpdateRequest("1.1.0", "b-next", b) with
        {
            DeploymentParameters = new Dictionary<string, string?>
            {
                [DeclaredParameter] = "b-next",
                [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
                [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = SecondAttachmentName,
            },
            AdoptDeclaredResourceWorkloadIds = new[] { "b-owned-resource" },
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<InstallPluginFromRepositoryResponse>();
        result!.WorkloadUpdateIntentId.Should().NotBeNull("A still has workload rows, so the type update needs the health gate");
        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginInstallations.AsNoTracking().SingleAsync(i => i.PluginTypeId == pluginTypeId))
            .InstalledVersion.Should().Be("1.0.0", "the type version commits only after the intercepted swap passes its health gate");
        var intent = await db.Workloads().Set<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadUpdateIntent>()
            .AsNoTracking().SingleAsync(i => i.Id == result.WorkloadUpdateIntentId);
        intent.GroupInstanceId.Should().Be(a);
        (intent.ReadOperatorParameters()?.Values ?? Array.Empty<string?>()).Should().NotContain("b-next");
        intent.GetAdoptedResourceWorkloadIds().Should().BeEmpty();
        (await ReadStoredParametersAsync(a))[DeclaredParameter].Should().Be("a-level");
    }

    [Fact]
    public async Task Type_preview_includes_workload_instances_and_skips_an_instance_without_workloads()
    {
        var repoId = await SeedReleaseAsync("octocat/type-preview-members", declareUserNamespace: true);
        await ArrangeInstalledInstanceAsync( repoId, Parameters("a-level", AttachmentName, "false"));
        var a = await FindInstanceAsync("Reseed Instance");
        var b = await CreateSecondInstanceAsync(Parameters("b-level", SecondAttachmentName, "true"));
        await SetInstanceOrderAsync(a, b);
        await SeedSecondReleaseAsync(repoId, declareUserNamespace: true);

        var withoutWorkload = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstances.Add(new PluginInstance(withoutWorkload, pluginTypeId, "No workload", false,
                new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero)));
            await db.SaveChangesAsync();
        }

        var response = await factory.CreateClient().GetAsync(
            $"/api/workloads/updates/preview?pluginInstanceId={a:D}&toVersion=1.1.0");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var instances = document.RootElement.GetProperty("instances").EnumerateArray().ToArray();
        instances.Select(row => row.GetProperty("moduleInstanceId").GetGuid()).Should().Contain(a).And.Contain(b);
        instances.Select(row => row.GetProperty("moduleInstanceId").GetGuid()).Should().NotContain(withoutWorkload);
    }

    [Fact]
    public async Task Targeted_wasm_update_keeps_an_enabled_sibling_enabled()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync($"wasm-update-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        var wasmPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", WasmAssetName));
        var wasmBytes = await File.ReadAllBytesAsync(wasmPath);
        var sha = Convert.ToHexString(SHA256.HashData(wasmBytes)).ToLowerInvariant();
        var repoId = Guid.NewGuid();
        var slug = $"octocat/{pluginTypeId}";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
            db.PluginRepositories.Add(new PluginRepository(repoId, slug, "WASM update", null, true,
                PluginRepositoryProvider.GitHub, TestAuthHandler.UserId, now));
            db.PluginRepositoryReleases.AddRange(
                WasmRelease(repoId, slug, sha, "1.0.0", now),
                WasmRelease(repoId, slug, sha, "1.1.0", now));
            await db.SaveAllAsync();
        }
        ConfigureAssetDownload(wasmBytes);

        var installed = await PostUpdateAsync(repoId, new InstallPluginFromRepositoryRequest("1.0.0", "WASM",
            AcknowledgedAnomalies: new[] { "unsigned_install" }));
        installed.IsSuccessStatusCode.Should().BeTrue(await installed.Content.ReadAsStringAsync());

        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
            db.PluginInstances.AddRange(
                new PluginInstance(a, pluginTypeId, "Enabled WASM sibling", true, now),
                new PluginInstance(b, pluginTypeId, "Disabled update target", false, now.AddSeconds(1)));
            await db.SaveAllAsync();
        }

        var updated = await PostUpdateAsync(repoId, new InstallPluginFromRepositoryRequest("1.1.0", "WASM",
            AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: b));
        updated.IsSuccessStatusCode.Should().BeTrue(await updated.Content.ReadAsStringAsync());
        using var verify = factory.Services.CreateScope();
        var enabled = await verify.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstances
            .AsNoTracking().Where(instance => instance.PluginTypeId == pluginTypeId && instance.IsEnabled)
            .Select(instance => instance.Id).ToListAsync();
        enabled.Should().Contain(a).And.NotContain(b);
    }

    private async Task<Guid> ArrangeOperatorNetworkInstallAsync(string slug)
    {
        var repoId = await SeedReleaseAsync(slug);
        await ArrangeInstalledInstanceAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "debug",
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] =
                WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
            [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = AttachmentName,
        });

        var stored = await ReadStoredParametersAsync();
        stored[WorkloadNetworkAttachmentGrammar.NetworkModeParameter]
            .Should().Be(WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
                "arrange sanity: the operator's chosen posture is PERSISTED — the reserved network keys survive the "
                + "per-workload install filter, which is what gives the backstop something to read");
        stored[WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter].Should().Be(AttachmentName);

        return repoId;
    }

    private async Task ArrangeInstalledInstanceAsync(
        Guid repoId, IReadOnlyDictionary<string, string?> parameters, bool enabled = false)
    {
        (await InstallAsync(repoId, parameters)).IsSuccessStatusCode.Should().BeTrue(
            "arrange: the plugin type must install before an instance of it can exist");

        var create = await factory.CreateInstanceAfterInstallAsync(pluginTypeId, "Reseed Instance", parameters, isEnabled: enabled);
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
    }

    private async Task<IReadOnlyDictionary<string, string?>> ReadStoredParametersAsync(Guid? targetId = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var instanceId = targetId ?? await db.PluginInstances.AsNoTracking()
            .Where(p => p.PluginTypeId == pluginTypeId)
            .OrderBy(p => p.CreatedAtUtc)
            .Select(p => (Guid?)p.Id)
            .FirstOrDefaultAsync();
        instanceId.Should().NotBeNull(
            $"the arrange must have added a plugin instance for '{pluginTypeId}' — with none there is no instance "
            + "whose stored parameters the backstop could read, and nothing below is testing a re-seed");

        var rows = await db.Workloads().WorkloadInstances.AsNoTracking()
            .Where(w => w.GroupInstanceId == instanceId!.Value && w.WorkloadId == WorkloadId)
            .ToListAsync();
        rows.Should().HaveCount(1,
            $"the deployment declares exactly one workload ('{WorkloadId}') and materialize is idempotent, so this "
            + $"install's instance {instanceId} must own exactly one row for it");

        var stored = rows[0].GetResolvedParameters();
        stored.Should().ContainKey(DeclaredParameter,
            "the install's parameter apply must have LANDED before any re-seed assertion means anything: every "
            + $"submission in this file carries '{DeclaredParameter}', and no filter can drop a DECLARED parameter, so "
            + "its absence means SetParametersAsync never persisted this submission at all (its throw is swallowed by "
            + "the deliberately best-effort ApplyDeploymentParametersAsync, so the install still returned 2xx). "
            + $"Workload row {rows[0].Id} is {rows[0].State} and stores: "
            + (stored.Count == 0 ? "<nothing>" : string.Join(", ", stored.Keys.OrderBy(k => k, StringComparer.Ordinal))));

        return stored;
    }

    private async Task<Guid> FindInstanceAsync(string name)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstances.AsNoTracking()
            .Where(p => p.PluginTypeId == pluginTypeId && p.DisplayName == name).Select(p => p.Id).SingleAsync();
    }

    private async Task<Guid> CreateSecondInstanceAsync(IReadOnlyDictionary<string, string?> parameters, bool enabled = false)
    {
        var response = await factory.CreateInstanceAfterInstallAsync(pluginTypeId, "Instance B", parameters, isEnabled: enabled);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await FindInstanceAsync("Instance B");
    }

    private static IReadOnlyDictionary<string, string?> Parameters(string level, string attachments, string userNamespace)
        => new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = level,
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
            [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = attachments,
            [UserNamespaceParameter] = userNamespace,
        };

    private static InstallPluginFromRepositoryRequest UpdateRequest(string version, string level, Guid instanceId)
        => new(version, "Instance B", AcknowledgedAnomalies: new[] { "unsigned_install" },
            WorkloadConsentAcknowledged: true,
            DeploymentParameters: new Dictionary<string, string?>
            {
                [DeclaredParameter] = level,
                [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
            }, InstanceId: instanceId);

    private async Task SeedSecondReleaseAsync(Guid repoId, bool declareUserNamespace)
    {
        var bytes = await File.ReadAllBytesAsync(HelloWorldManifest.DllPath);
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, "1.1.0", DateTimeOffset.UtcNow,
            BuildManifest(sha, declareUserNamespace, "1.1.0"),
            $"https://github.com/octocat/targeted/releases/download/v1.1.0/{HelloWorldManifest.DllAssetName}",
            sha, isYanked: false, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private PluginRepositoryRelease WasmRelease(Guid repoId, string slug, string sha, string version, DateTimeOffset now)
    {
        var manifest = $$"""
        {"pluginTypeId":"{{pluginTypeId}}","version":"{{version}}","displayName":"WASM update",
         "loader":"wasm","minSdkVersion":"{{DeclaredManifests.MinSdkVersion}}","moduleAssetName":"{{WasmAssetName}}","abiVersion":"1.0.0","sha256":"{{sha}}","capabilities":[]}
        """;
        return new PluginRepositoryRelease(Guid.NewGuid(), repoId, version, now, manifest,
            $"https://github.com/{slug}/releases/download/v{version}/{WasmAssetName}", sha, isYanked: false, now);
    }

    private async Task SetInstanceOrderAsync(Guid oldestId, Guid newestId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await db.PluginInstances.Where(p => p.Id == oldestId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.CreatedAtUtc, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        await db.PluginInstances.Where(p => p.Id == newestId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.CreatedAtUtc, new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero)));
    }

    private async Task AssertConfigAsync(Guid instanceId, string expected)
    {
        using var scope = factory.Services.CreateScope();
        var setting = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == instanceId.ToString("N") && s.SettingKey == "settings");
        setting.ValueJson.Should().Contain(expected);
    }

    private Task<HttpResponseMessage> PostUpdateAsync(Guid repoId, InstallPluginFromRepositoryRequest request)
        => factory.CreateClient().PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install", request);

    private async Task<WorkloadPrivilegeRequirements> ReadRecordedProfileAsync(Guid repoId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var consent = scope.ServiceProvider.GetRequiredService<IDeploymentConsentStore>();
        var recordedProfile = await consent.GetProfileAsync(repoId, pluginTypeId, CancellationToken.None);

        recordedProfile.Should().NotBeNull("the install path records the consented profile it derived");
        return recordedProfile!.Workloads[WorkloadId];
    }

    private async Task<Guid> SeedReleaseAsync(string slug, bool declareUserNamespace = false)
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"reseed-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);

        var dllBytes = await File.ReadAllBytesAsync(
            HelloWorldManifest.DllPath);
        var repoId = Guid.NewGuid();
        var sha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

            db.PluginRepositories.Add(new PluginRepository(
                repoId, slug, "Reseed Plugin", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, clock.UtcNow));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, "1.0.0", clock.UtcNow,
                BuildManifest(sha, declareUserNamespace),
                $"https://github.com/{slug}/releases/download/v1.0.0/{HelloWorldManifest.DllAssetName}",
                sha, isYanked: false, clock.UtcNow));
            await db.SaveAllAsync();
        }

        ConfigureAssetDownload(dllBytes);
        return repoId;
    }

    private string BuildManifest(string sha, bool declareUserNamespace, string version = "1.0.0") => $$"""
    {
      "pluginTypeId": "{{pluginTypeId}}",
      "version": "{{version}}",
      "displayName": "Reseed Plugin",
      "dllAssetName": "{{HelloWorldManifest.DllAssetName}}",
      "minSdkVersion": "{{DeclaredManifests.MinSdkVersion}}",
      "declared": {{HelloWorldManifest.SectionJson}},
      "sha256": "{{sha}}",
      "permissions": [ { "code": "workloads.deploy", "required": true } ],
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "{{WorkloadId}}",
            "displayName": "Adapter",
            "image": { "ref": "registry.example.com/reeve/adapter", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "single-node",
            "network": { "hostNetwork": true },
            "parameters": [
              { "name": "{{DeclaredParameter}}", "type": "text", "displayName": "Log level" }{{(declareUserNamespace ? ", { \"name\": \"" + UserNamespaceParameter + "\", \"type\": \"boolean\", \"hint\": \"author hint\" }" : "")}}
            ],
            "health": { "mode": "adapter-session" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    private void ConfigureAssetDownload(byte[] dllBytes)
        => factory.GitHubHttpResponder = (req, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new ByteArrayContent(dllBytes),
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            resp.Content.Headers.ContentLength = dllBytes.LongLength;
            return Task.FromResult(resp);
        };

    private async Task<HttpResponseMessage> InstallAsync(Guid repoId, IReadOnlyDictionary<string, string?> parameters)
    {
        Guid? oldest;
        using (var scope = factory.Services.CreateScope())
            oldest = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstances.AsNoTracking()
                .Where(p => p.PluginTypeId == pluginTypeId)
                .OrderBy(p => p.CreatedAtUtc)
                .Select(p => (Guid?)p.Id)
                .FirstOrDefaultAsync();
        return await factory.CreateClient().PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(
                "1.0.0",
                "Reseed Instance",
                IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" },
                WorkloadConsentAcknowledged: true,
                DeploymentParameters: parameters,
                InstanceId: oldest));
    }
}
