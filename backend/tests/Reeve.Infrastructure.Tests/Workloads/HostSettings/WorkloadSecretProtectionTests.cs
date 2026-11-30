using Reeve.Workloads.Abstractions.Contracts;
using NSubstitute;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.HostSettings;

public sealed class WorkloadSecretProtectionTests
{
    private readonly Microsoft.AspNetCore.DataProtection.IDataProtectionProvider keys = Keys();
    private readonly WorkloadSecretProtection protection;

    public WorkloadSecretProtectionTests() => protection = new WorkloadSecretProtection(keys, Rules());

    [Fact]
    public void Every_secret_field_is_protected_and_nothing_else_changes()
    {
        var document = Installation();

        var stored = protection.Protect(document);

        var docker = Entry(stored, DockerProvider.Id);
        docker["registryCredentials"]![0]!["token"]!.GetValue<string>().Should().StartWith("enc:").And.NotContain(DockerToken);
        docker["registryCredentials"]![1]!["token"]!.GetValue<string>().Should().StartWith("enc:");
        docker["registryCredentials"]![0]!["hostPattern"]!.GetValue<string>().Should().Be("registry.test");
        Entry(stored, KubernetesProvider.Id)["kubeconfig"]!.GetValue<string>().Should().StartWith("enc:").And.NotContain(Kubeconfig);
        Entry(stored, KubernetesProvider.Id)["namespace"]!.GetValue<string>().Should().Be("reeve");
        stored.Mirrors.Should().BeEquivalentTo(document.Mirrors);
    }

    [Fact]
    public void Unprotecting_what_was_protected_returns_the_plaintext()
    {
        var document = Installation();

        var restored = protection.Unprotect(protection.Protect(document));

        Same(restored, document).Should().BeTrue();
    }

    [Fact]
    public void A_secret_is_protected_under_the_host_purpose_and_not_under_the_orchestrator_settings_one()
    {
        var stored = protection.Protect(Installation());
        var payload = Entry(stored, KubernetesProvider.Id)["kubeconfig"]!.GetValue<string>()["enc:".Length..];

        keys.CreateProtector(WorkloadSecretProtection.Purpose).Unprotect(payload).Should().Be(Kubeconfig);
        var otherPurpose = () => keys.CreateProtector("Reeve.Workloads.OrchestratorSettings").Unprotect(payload);
        otherPurpose.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void A_secret_that_is_empty_stays_empty()
    {
        var document = Doc("""{"providers":{"docker":{"registryCredentials":[{"hostPattern":"h","username":"u","token":""}]}}}""");

        var stored = protection.Protect(document);

        Entry(stored, DockerProvider.Id)["registryCredentials"]![0]!["token"]!.GetValue<string>().Should().BeEmpty();
    }

    [Fact]
    public void A_secret_stored_without_the_prefix_is_refused_rather_than_read_as_plaintext()
    {
        var document = Installation();

        var act = () => protection.Unprotect(document);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_secret_whose_key_is_gone_reads_as_not_set_and_is_reported_while_the_others_survive()
    {
        var lost = ProtectedToken(new WorkloadSecretProtection(Keys(), Rules()), "lost-token");
        var kept = ProtectedToken(protection, "kept-token");
        var stored = Doc(
            """
            {"providers":{"docker":{"registryCredentials":[
              {"hostPattern":"lost","username":"u","token":"@LOST@"},
              {"hostPattern":"kept","username":"u","token":"@KEPT@"}]}}}
            """.Replace("@LOST@", lost).Replace("@KEPT@", kept));
        var unreadable = new List<WorkloadSecretField>();

        var restored = protection.Unprotect(stored, unreadable);

        var credentials = Entry(restored, DockerProvider.Id)["registryCredentials"]!.AsArray();
        credentials[0]!["token"]!.GetValue<string>().Should().BeEmpty();
        credentials[1]!["token"]!.GetValue<string>().Should().Be("kept-token");
        unreadable.Should().ContainSingle().Which.Path.Should().Be("/registryCredentials/0/token");
    }

    private static string ProtectedToken(WorkloadSecretProtection by, string token) =>
        Entry(
                by.Protect(Doc("""{"providers":{"docker":{"registryCredentials":[{"hostPattern":"h","username":"u","token":"@T@"}]}}}""".Replace("@T@", token))),
                DockerProvider.Id)["registryCredentials"]![0]!["token"]!.GetValue<string>();

    private static WorkloadSecretProtection OverSecrets(params WorkloadSecretField[] fields)
    {
        var stub = NSubstitute.Substitute.For<IWorkloadOrchestratorSettingsRules>();
        stub.Secrets(default!).ReturnsForAnyArgs(fields);
        return new WorkloadSecretProtection(Keys(), stub);
    }

    private static WorkloadOrchestratorSettings DocumentWith(string provider, string entryJson) =>
        Doc("{\"providers\":{\"" + provider + "\":" + entryJson + "}}");

    [Fact]
    public void A_secret_of_a_provider_with_no_entry_changes_nothing()
    {
        var document = DocumentWith("docker", "{}");

        var protectedDocument = OverSecrets(new WorkloadSecretField(KubernetesProvider.Id, "/token", "x")).Protect(document);

        Same(protectedDocument, document).Should().BeTrue();
    }

    [Fact]
    public void A_secret_of_a_provider_whose_entry_is_null_changes_nothing()
    {
        var document = DocumentWith("kubernetes", "null");

        var act = () => OverSecrets(new WorkloadSecretField(KubernetesProvider.Id, "/token", "x")).Protect(document);

        act.Should().NotThrow();
    }

    [Fact]
    public void A_stored_secret_without_the_prefix_is_refused_naming_its_provider_and_path()
    {
        var act = () => OverSecrets(new WorkloadSecretField(DockerProvider.Id, "/registryCredentials/0/token", "plain")).Unprotect(Doc("{}"));

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "The stored secret at '/registryCredentials/0/token' of provider 'docker' is not protected, and is not read as plaintext.");
    }

    [Fact]
    public void A_secret_path_unescapes_slashes_and_tildes_in_its_segments()
    {
        var document = DocumentWith("docker", """{"a/b":"x","c~d":"y"}""");

        var stored = OverSecrets(
            new WorkloadSecretField(DockerProvider.Id, "/a~1b", "one"),
            new WorkloadSecretField(DockerProvider.Id, "/c~0d", "two")).Protect(document);

        var entry = Entry(stored, DockerProvider.Id);
        entry["a/b"]!.GetValue<string>().Should().StartWith("enc:");
        entry["c~d"]!.GetValue<string>().Should().StartWith("enc:");
        entry.Count.Should().Be(2);
    }

    [Fact]
    public void A_secret_path_may_end_in_an_array_element()
    {
        var document = DocumentWith("docker", """{"tokens":["x","y"]}""");

        var stored = OverSecrets(new WorkloadSecretField(DockerProvider.Id, "/tokens/1", "secret")).Protect(document);

        var tokens = Entry(stored, DockerProvider.Id)["tokens"]!.AsArray();
        tokens[0]!.GetValue<string>().Should().Be("x");
        tokens[1]!.GetValue<string>().Should().StartWith("enc:");
    }

    [Fact]
    public void A_secret_path_through_a_missing_node_is_refused_naming_the_path()
    {
        var document = DocumentWith("docker", "{}");

        var act = () => OverSecrets(new WorkloadSecretField(DockerProvider.Id, "/missing/token", "x")).Protect(document);

        act.Should().Throw<InvalidOperationException>().WithMessage("No value at '/missing/token'.");
    }
}
