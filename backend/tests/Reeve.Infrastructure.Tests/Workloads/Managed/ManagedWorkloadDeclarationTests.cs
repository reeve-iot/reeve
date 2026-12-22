using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Managed;

public sealed class ManagedWorkloadDeclarationTests : IDisposable
{
    private readonly KnownSecretRegistry knownSecrets = new();
    private readonly Dictionary<string, string> references = new(StringComparer.Ordinal);
    private readonly string secretFile = Path.GetTempFileName();

    public void Dispose() => File.Delete(secretFile);

    private DeclaredWorkloadSettingsReader Reader(string json) => new(
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build(),
        ManagedDirectoryState.None, new References(references), knownSecrets, new FakeTimeProvider());

    private Task<WorkloadDeclaration<DeclaredWorkloadProviders>> DeclareProviders(string section) =>
        Reader($$"""{ "Managed": { "WorkloadProviders": {{section}} } }""").ProvidersAsync(CancellationToken.None);

    private Task<WorkloadDeclaration<DeclaredWorkloadOrchestrator>> DeclareSelection(string section) =>
        Reader($$"""{ "Managed": { "WorkloadOrchestrator": {{section}} } }""").OrchestratorAsync(CancellationToken.None);

    [Fact]
    public async Task A_full_declaration_of_every_provider_is_read_and_its_secrets_may_come_by_file_or_reference()
    {
        await File.WriteAllTextAsync(secretFile, "file-kubeconfig\n");
        references["vault:registry#other"] = "referenced-token";

        var (declared, problem) = await DeclareProviders(
            $$"""
            {
              "Docker": {
                "SocketUri": "unix:///var/run/docker.sock", "GatewayUrl": "ws://reeve:5000",
                "RegistryCredentials": [
                  { "HostPattern": "registry.test", "Username": "deploy", "Token": "inline-token", "AuthType": "bearer" },
                  { "HostPattern": "other.test", "Username": "deploy", "Token_REF": "vault:registry#other" }
                ]
              },
              "Kubernetes": { "Namespace": "reeve", "ConnectionMode": "remoteKubeconfig", "Kubeconfig_FILE": "{{secretFile}}", "DefaultStorageClassName": "fast" },
              "Manual": { "ExternalGatewayUrl": "wss://reeve.example.test" }
            }
            """);

        problem.Should().BeNull();
        declared!.Docker!.RegistryCredentials!.Select(credential => credential.Token).Should().Equal("inline-token", "referenced-token");
        declared.Docker.RegistryCredentials![0].AuthType.Should().Be(DeclaredRegistryAuthType.Bearer);
        declared.Kubernetes!.Kubeconfig.Should().Be("file-kubeconfig");
        declared.Manual!.ExternalGatewayUrl.Should().Be("wss://reeve.example.test");
        knownSecrets.Mask("inline-token referenced-token file-kubeconfig")
            .Should().NotContain("inline-token").And.NotContain("referenced-token").And.NotContain("file-kubeconfig");
    }

    [Theory]
    [InlineData("""{ "Kubernetes": { "Kubeconfig_REF": "vault:missing#key" } }""", "Kubernetes:Kubeconfig (vault:missing#key)")]
    [InlineData("""{ "Kubernetes": { "Kubeconfig_FILE": "/does/not/exist" } }""", "Kubernetes:Kubeconfig (/does/not/exist)")]
    public async Task A_secret_that_does_not_resolve_is_named_with_its_source(string section, string expected)
    {
        var (declared, problem) = await DeclareProviders(section);

        declared.Should().BeNull();
        problem.Should().Be($"Cannot resolve {expected}");
    }

    [Theory]
    [InlineData("""{ "Kubernetes": { "Namespace_REF": "vault:a#b" } }""", "Kubernetes:Namespace_REF is not a secret setting")]
    [InlineData("""{ "Kubernetes": { "ConnectionMode": "sideways" } }""", "Kubernetes:ConnectionMode has a value or shape that does not fit its setting")]
    public async Task A_setting_that_cannot_be_read_is_named(string section, string expected)
    {
        (await DeclareProviders(section)).Problem.Should().Be(expected);
    }

    [Fact]
    public async Task A_section_that_is_gone_says_that_the_stored_settings_stay_in_force()
    {
        (await Reader("{}").ProvidersAsync(CancellationToken.None)).Problem
            .Should().StartWith("The section Managed:WorkloadProviders is no longer present").And.Contain("stored settings stay in force");
    }

    [Fact]
    public async Task A_provider_is_configured_exactly_when_its_key_is_declared()
    {
        var declared = await DeclareProviders("""{ "Manual": { "ExternalGatewayUrl": "wss://reeve.example.test" } }""");
        var record = declared.Declared!;

        ManagedWorkloadProjection.ConfiguredProviders(record).Should().BeEquivalentTo([ManualProvider.Id]);
        ManagedWorkloadProjection.Entries(record).Keys.Should().BeEquivalentTo([ManualProvider.Id]);
    }

    [Fact]
    public async Task A_provider_declared_with_an_empty_value_counts_as_declared()
    {
        var declared = await DeclareProviders("""{ "Manual": { "ExternalGatewayUrl": "" }, "Docker": { "SocketUri": "" } }""");
        var record = declared.Declared!;

        declared.Problem.Should().BeNull();
        ManagedWorkloadProjection.ConfiguredProviders(record).Should().BeEquivalentTo([ManualProvider.Id, DockerProvider.Id]);
    }

    [Theory]
    [InlineData("Manual")]
    [InlineData("Docker")]
    [InlineData("Kubernetes")]
    public async Task A_provider_declared_as_an_empty_object_is_refused_naming_it_because_the_configuration_cannot_carry_it(string provider)
    {
        var declared = await DeclareProviders(provider == "Manual"
            ? """{ "Manual": {} }"""
            : $$"""{ "{{provider}}": {}, "Manual": { "ExternalGatewayUrl": "wss://x.test" } }""");

        declared.Problem.Should().StartWith(provider);
    }

    [Fact]
    public async Task A_section_with_no_provider_is_refused()
    {
        (await DeclareProviders("""{ "Unknown": {} }""")).Problem.Should().NotBeNull();
    }

    [Fact]
    public async Task A_registry_credential_without_a_token_in_any_form_is_refused_while_a_reference_is_enough()
    {
        var without = await DeclareProviders("""{ "Docker": { "RegistryCredentials": [ { "HostPattern": "r.test", "Username": "u" } ] } }""");
        references["vault:r#t"] = "token";
        var byReference = await DeclareProviders("""{ "Docker": { "RegistryCredentials": [ { "HostPattern": "r.test", "Username": "u", "Token_REF": "vault:r#t" } ] } }""");

        without.Problem.Should().Contain("RegistryCredentials:0:Token");
        byReference.Problem.Should().BeNull();
    }

    [Fact]
    public async Task A_secret_declared_in_two_forms_is_refused()
    {
        var declared = await DeclareProviders("""{ "Kubernetes": { "Kubeconfig": "inline", "Kubeconfig_REF": "vault://kubeconfig" } }""");

        declared.Problem.Should().StartWith("Kubernetes:Kubeconfig has more than one source");
    }

    [Fact]
    public async Task The_selection_needs_an_explicit_provider_the_build_compiles_in()
    {
        (await DeclareSelection("""{ "Provider": "kubernetes" }""")).Problem.Should().BeNull();
        (await DeclareSelection("""{ "Provider": "KUBERNETES" }""")).Problem.Should().BeNull();
        (await DeclareSelection("""{ "Mirrors": [] }""")).Problem.Should().Contain("Provider is required");
        (await DeclareSelection("""{ "Provider": "automatic" }""")).Problem.Should().Contain("automatic");
        (await DeclareSelection("""{ "Provider": "nomad" }""")).Problem.Should().NotBeNull();
    }

    [Theory]
    [InlineData("Orchestrator", "ProbeResultMaxAgeMinutes", """{ "Provider": "docker", "ProbeResultMaxAgeMinutes": 30 }""")]
    [InlineData("Providers", "ProbeImage", """{ "Docker": { "ProbeImage": "mirror.test/probe:1" } }""")]
    [InlineData("Providers", "ProbeImage", """{ "Kubernetes": { "Namespace": "reeve", "ProbeImage": "mirror.test/probe:1" } }""")]
    public async Task A_managed_file_still_declaring_ProbeImage_or_ProbeResultMaxAgeMinutes_is_invalid_naming_the_key(string feature, string key, string section)
    {
        var problem = feature == "Orchestrator" ? (await DeclareSelection(section)).Problem : (await DeclareProviders(section)).Problem;

        problem.Should().Contain($"{key} is not a setting of");
    }

    [Fact]
    public async Task A_mirror_with_an_empty_side_is_refused()
    {
        (await DeclareSelection("""{ "Provider": "docker", "Mirrors": [ { "MatchRegistry": "docker.io", "MirrorRegistry": " " } ] }""")).Problem
            .Should().Contain("Mirrors:0:MirrorRegistry");
    }

    [Fact]
    public async Task The_selection_reads_with_the_defaults_for_what_is_not_declared()
    {
        var declared = await DeclareSelection("""{ "Provider": "Manual" }""");
        var selection = ManagedWorkloadProjection.Selection(declared.Declared!);

        selection.Provider.Should().Be(ManualProvider.Id);
        selection.Mirrors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task The_retired_unpinned_images_key_is_refused_by_name(string value)
    {
        var declared = await DeclareSelection($$"""{ "Provider": "Manual", "AllowUnpinnedImages": {{value}} }""");

        declared.Problem.Should().Contain("AllowUnpinnedImages was removed in 1.5.0").And.Contain("delete the key");
    }

    [Fact]
    public async Task A_declared_kubernetes_entry_projects_onto_the_library_document_with_the_library_names()
    {
        var record = (await DeclareProviders(
            """{ "Kubernetes": { "Namespace": "reeve", "ConnectionMode": "remoteKubeconfig", "Kubeconfig": "cfg", "AllowUnsupportedOverrides": true, "GatewayUrl": "ws://g.test" } }""")).Declared!;

        var entry = ManagedWorkloadProjection.Entries(record)[KubernetesProvider.Id];

        entry.GetProperty("namespace").GetString().Should().Be("reeve");
        entry.GetProperty("connectionMode").GetString().Should().Be("remoteKubeconfig");
        entry.GetProperty("kubeconfig").GetString().Should().Be("cfg");
        entry.GetProperty("allowUnsupportedOverrides").GetBoolean().Should().BeTrue();
        entry.GetProperty("gatewayUrl").GetString().Should().Be("ws://g.test");
    }

    private sealed class References(IReadOnlyDictionary<string, string> values) : ISecretResolver
    {
        public Task<SecretValue> ResolveAsync(string reference, CancellationToken cancellationToken = default) =>
            values.TryGetValue(reference, out var value)
                ? Task.FromResult(new SecretValue(value))
                : throw new SecretProviderException(SecretProviderFailureKind.NotFound, "not found");

        public Task<SecretValue> ResolveUncachedAsync(string reference, CancellationToken cancellationToken = default) => ResolveAsync(reference, cancellationToken);
    }
}
