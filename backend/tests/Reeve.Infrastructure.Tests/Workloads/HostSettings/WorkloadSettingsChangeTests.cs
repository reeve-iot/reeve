using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.HostSettings;

public sealed class WorkloadSettingsChangeTests
{
    private readonly IWorkloadOrchestratorSettingsRules rules = Rules();

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Saving_a_provider_changes_that_entry_and_nothing_else()
    {
        var stored = Installation();

        var saved = WorkloadSettingsChange.ReplaceProviderEntry(rules, stored, KubernetesProvider.Id, Json("""{"namespace":"reeve-next"}"""));

        Entry(saved, KubernetesProvider.Id)["namespace"]!.GetValue<string>().Should().Be("reeve-next");
        UntouchedDockerEntryIsIntact(saved);
        saved.Provider.Should().Be(stored.Provider);
        saved.Mirrors.Should().BeEquivalentTo(stored.Mirrors);
        saved.AllowUnpinnedImages.Should().Be(stored.AllowUnpinnedImages);
    }

    private static void UntouchedDockerEntryIsIntact(WorkloadOrchestratorSettings saved)
    {
        var docker = Entry(saved, DockerProvider.Id);
        docker["socketUri"]!.GetValue<string>().Should().Be("unix:///var/run/docker.sock");
        docker["registryCredentials"]![0]!["token"]!.GetValue<string>().Should().Be(DockerToken);
        docker["registryCredentials"]![1]!["token"]!.GetValue<string>().Should().Be($"second-{DockerToken}");
    }

    [Fact]
    public void A_masked_registry_token_keeps_the_stored_one()
    {
        var entry = Json("""{"registryCredentials":[{"hostPattern":"registry.test","username":"deploy","token":"***"},{"hostPattern":"mirror.test","username":"other","token":"***"}]}""");

        var saved = WorkloadSettingsChange.ReplaceProviderEntry(rules, Installation(), DockerProvider.Id, entry);

        var credentials = Entry(saved, DockerProvider.Id)["registryCredentials"]!;
        credentials[0]!["token"]!.GetValue<string>().Should().Be(DockerToken);
        credentials[1]!["token"]!.GetValue<string>().Should().Be($"second-{DockerToken}");
    }

    [Fact]
    public void An_omitted_registry_token_keeps_the_stored_one()
    {
        var entry = Json("""{"registryCredentials":[{"hostPattern":"registry.test","username":"deploy-renamed"},{"hostPattern":"mirror.test","username":"other","token":"rotated"}]}""");

        var saved = WorkloadSettingsChange.ReplaceProviderEntry(rules, Installation(), DockerProvider.Id, entry);

        var credentials = Entry(saved, DockerProvider.Id)["registryCredentials"]!;
        credentials[0]!["token"]!.GetValue<string>().Should().Be(DockerToken);
        credentials[0]!["username"]!.GetValue<string>().Should().Be("deploy-renamed");
        credentials[1]!["token"]!.GetValue<string>().Should().Be("rotated");
    }

    [Fact]
    public void An_omitted_registry_credentials_list_keeps_every_stored_credential_with_its_token()
    {
        var saved = WorkloadSettingsChange.ReplaceProviderEntry(rules, Installation(), DockerProvider.Id, Json("""{"socketUri":"unix:///other.sock"}"""));

        var docker = Entry(saved, DockerProvider.Id);
        docker["socketUri"]!.GetValue<string>().Should().Be("unix:///other.sock");
        docker["registryCredentials"]!.AsArray().Should().HaveCount(2);
        docker["registryCredentials"]![0]!["token"]!.GetValue<string>().Should().Be(DockerToken);
        docker["registryCredentials"]![1]!["token"]!.GetValue<string>().Should().Be($"second-{DockerToken}");
    }

    [Fact]
    public void An_explicit_empty_registry_credentials_list_clears_them()
    {
        var saved = WorkloadSettingsChange.ReplaceProviderEntry(rules, Installation(), DockerProvider.Id, Json("""{"registryCredentials":[]}"""));

        Entry(saved, DockerProvider.Id)["registryCredentials"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public void An_omitted_kubeconfig_keeps_the_stored_one_and_an_explicit_null_clears_it()
    {
        var kept = WorkloadSettingsChange.ReplaceProviderEntry(rules, Installation(), KubernetesProvider.Id, Json("""{"namespace":"reeve"}"""));
        var cleared = WorkloadSettingsChange.ReplaceProviderEntry(rules, Installation(), KubernetesProvider.Id, Json("""{"namespace":"reeve","kubeconfig":null}"""));

        Entry(kept, KubernetesProvider.Id)["kubeconfig"]!.GetValue<string>().Should().Be(Kubeconfig);
        Entry(cleared, KubernetesProvider.Id)["kubeconfig"].Should().BeNull();
    }

    [Fact]
    public void A_masked_secret_with_nothing_stored_is_refused_naming_the_host()
    {
        var entry = Json("""{"registryCredentials":[{"hostPattern":"unknown.test","username":"u","token":"***"}]}""");

        var act = () => WorkloadSettingsChange.ReplaceProviderEntry(rules, Installation(), DockerProvider.Id, entry);

        act.Should().Throw<ArgumentException>().WithMessage("*unknown.test*");
    }

    [Fact]
    public void An_entry_with_no_fields_means_defaults_and_keeps_the_entry()
    {
        var saved = WorkloadSettingsChange.ReplaceProviderEntry(rules, Installation(), ManualProvider.Id, Json("{}"));

        saved.Providers.Should().ContainKey(ManualProvider.Id);
        Entry(saved, ManualProvider.Id).Should().BeEmpty();
        saved.Providers.Should().ContainKey(KubernetesProvider.Id).And.ContainKey(DockerProvider.Id);
    }

    [Fact]
    public void The_gateway_url_travels_in_the_entry()
    {
        var saved = WorkloadSettingsChange.ReplaceProviderEntry(rules, Installation(), DockerProvider.Id, Json("""{"gatewayUrl":"ws://reeve:8080"}"""));

        GatewayUrlsInDocument.Read(saved).DockerGatewayUrl.Should().Be("ws://reeve:8080");
    }

    [Fact]
    public void A_null_gateway_url_clears_the_stored_one()
    {
        var stored = GatewayUrlsInDocument.With(Installation(), new Reeve.Infrastructure.Workloads.HostBootstrap.GatewaySettingsRow("ws://docker", null, null, null));

        var saved = WorkloadSettingsChange.ReplaceProviderEntry(rules, stored, DockerProvider.Id, Json("""{"gatewayUrl":null}"""));

        GatewayUrlsInDocument.Read(saved).DockerGatewayUrl.Should().BeNull();
    }

    [Fact]
    public void An_entry_that_is_not_an_object_is_refused()
    {
        var act = () => WorkloadSettingsChange.ReplaceProviderEntry(rules, Installation(), DockerProvider.Id, Json("[]"));

        act.Should().Throw<ArgumentException>().WithMessage("*docker*JSON object*");
    }

    [Fact]
    public void A_credential_without_a_stored_token_to_keep_is_refused_as_a_bad_request()
    {
        var entry = Json("""{"registryCredentials":[{"hostPattern":"new.test","username":"u"}]}""");

        var act = () => WorkloadSettingsChange.ReplaceProviderEntry(rules, Installation(), DockerProvider.Id, entry);

        act.Should().Throw<ArgumentException>().WithMessage("*docker*");
    }

    [Fact]
    public void Saving_the_selection_changes_the_selection_and_leaves_every_entry_alone()
    {
        var stored = Installation();
        var selection = new WorkloadOrchestratorConfig
        {
            Provider = ManualProvider.Id,
            AllowUnpinnedImages = false,
            Mirrors = [new RegistryMirror { MatchRegistry = "ghcr.io", MirrorRegistry = "mirror.test" }],
        };

        var saved = WorkloadSettingsChange.ReplaceSelection(rules, stored, selection);

        saved.Provider.Should().Be(ManualProvider.Id);
        saved.AllowUnpinnedImages.Should().BeFalse();
        saved.Mirrors.Should().ContainSingle().Which.MatchRegistry.Should().Be("ghcr.io");
        saved.ReconciliationPaused.Should().Be(stored.ReconciliationPaused);
        UntouchedDockerEntryIsIntact(saved);
        Entry(saved, KubernetesProvider.Id)["namespace"]!.GetValue<string>().Should().Be("reeve");
        Entry(saved, KubernetesProvider.Id)["kubeconfig"]!.GetValue<string>().Should().Be(Kubeconfig);
    }

    [Fact]
    public void A_selection_with_no_provider_is_auto_detect()
    {
        var saved = WorkloadSettingsChange.ReplaceSelection(rules, Installation(), new WorkloadOrchestratorConfig());

        saved.Provider.Should().BeNull();
    }

    [Fact]
    public void A_selection_with_an_empty_mirror_is_refused_naming_the_field()
    {
        var selection = new WorkloadOrchestratorConfig { Mirrors = [new RegistryMirror { MatchRegistry = "", MirrorRegistry = "mirror.test" }] };

        var act = () => WorkloadSettingsChange.ReplaceSelection(rules, Installation(), selection);

        act.Should().Throw<ArgumentException>().WithMessage("*mirrors[0].matchRegistry*");
    }

    [Fact]
    public void A_selection_with_null_mirrors_is_refused_as_a_bad_request_not_a_crash()
    {
        var selection = new WorkloadOrchestratorConfig { Mirrors = null! };

        var act = () => WorkloadSettingsChange.ReplaceSelection(rules, Installation(), selection);

        act.Should().Throw<ArgumentException>().WithMessage("*mirrors*");
    }

    private const string RemoteKubeconfig =
        """
        {"apiVersion":"v1","kind":"Config","clusters":[{"name":"c","cluster":{"server":"https://k8s.test:6443","certificate-authority-data":"Y2VydA=="}}],
         "contexts":[{"name":"prod","context":{"cluster":"c","user":"u"}}],"current-context":"prod","users":[{"name":"u","user":{"token":"t"}}]}
        """;

    private static WorkloadOrchestratorSettings InstallationWithKubeconfigNotSet() =>
        Installation().WithProvider(
            KubernetesProvider.Id,
            new { @namespace = "reeve", connectionMode = "remoteKubeconfig", kubeconfigContext = "prod" });

    [Fact]
    public void A_stored_entry_with_a_secret_not_set_does_not_block_a_write_to_another_entry()
    {
        var stored = InstallationWithKubeconfigNotSet();

        var saved = WorkloadSettingsChange.ReplaceProviderEntry(rules, stored, DockerProvider.Id, Json("""{"socketUri":"unix:///other.sock","registryCredentials":[]}"""));

        Entry(saved, DockerProvider.Id)["socketUri"]!.GetValue<string>().Should().Be("unix:///other.sock");
        Entry(saved, KubernetesProvider.Id)["namespace"]!.GetValue<string>().Should().Be("reeve");
        Entry(saved, KubernetesProvider.Id)["kubeconfig"]?.GetValue<string>().Should().BeNullOrEmpty();
    }

    [Fact]
    public void A_stored_entry_with_a_secret_not_set_does_not_block_a_selection_write()
    {
        var saved = WorkloadSettingsChange.ReplaceSelection(
            rules, InstallationWithKubeconfigNotSet(), new WorkloadOrchestratorConfig { Provider = DockerProvider.Id, Mirrors = [] });

        saved.Provider.Should().Be(DockerProvider.Id);
    }

    [Fact]
    public void Entering_the_missing_kubeconfig_keeps_the_placement_of_the_entry_and_is_not_a_relocation()
    {
        var stored = InstallationWithKubeconfigNotSet();

        var saved = WorkloadSettingsChange.ReplaceProviderEntry(
            rules, stored, KubernetesProvider.Id,
            Json(new JsonObject
            {
                ["namespace"] = "reeve", ["connectionMode"] = "remoteKubeconfig", ["kubeconfigContext"] = "prod", ["kubeconfig"] = RemoteKubeconfig,
            }.ToJsonString()));

        Entry(saved, KubernetesProvider.Id)["kubeconfig"]!.GetValue<string>().Should().Be(RemoteKubeconfig);
        var verdict = Judge(stored, [InstanceOn(KubernetesProvider.Id)]).JudgeAsync(saved, Reeve.Infrastructure.Workloads.HostSettings.WorkloadHostFactsFactory.For(false), CancellationToken.None).GetAwaiter().GetResult();
        verdict.Blocks.Should().NotContain(block => block.Code == WorkloadSettingsBlockCodes.ProviderInUse);
    }

    [Fact]
    public void An_entry_written_without_its_required_secret_is_still_refused_even_when_the_stored_one_was_not_set()
    {
        var act = () => WorkloadSettingsChange.ReplaceProviderEntry(
            rules, InstallationWithKubeconfigNotSet(), KubernetesProvider.Id,
            Json("""{"namespace":"reeve","connectionMode":"remoteKubeconfig"}"""));

        act.Should().Throw<ArgumentException>().WithMessage("*kubeconfig*");
    }

    [Fact]
    public void A_full_document_that_repeats_an_entry_with_a_secret_not_set_changes_nothing_there_and_is_accepted()
    {
        var stored = InstallationWithKubeconfigNotSet();
        var submitted = stored with { ReconciliationPaused = !stored.ReconciliationPaused };

        var prepared = WorkloadSettingsSubmission.Prepare(rules, submitted, stored);

        prepared.ReconciliationPaused.Should().Be(submitted.ReconciliationPaused);
    }

    [Fact]
    public void The_pause_changes_nothing_else_and_needs_no_valid_document()
    {
        var stored = Doc("""{"mirrors":[{"matchRegistry":"","mirrorRegistry":""}]}""");

        var paused = WorkloadSettingsChange.SetPaused(stored, true);

        paused.ReconciliationPaused.Should().BeTrue();
        Node(paused with { ReconciliationPaused = false }).ToJsonString().Should().Be(Node(stored).ToJsonString());
        WorkloadSettingsChange.SetPaused(paused, false).ReconciliationPaused.Should().BeFalse();
    }
}
