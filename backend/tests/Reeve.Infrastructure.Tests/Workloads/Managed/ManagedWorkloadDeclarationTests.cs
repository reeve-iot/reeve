using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Abstractions;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Observability;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Managed;

public sealed class ManagedWorkloadDeclarationTests
{
    private static IConfiguration Json(string json) =>
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();

    private static AppliedSnapshotDeclared DeclareProviders(string section)
    {
        var configuration = Json($$"""{ "Managed": { "WorkloadProviders": {{section}} } }""");
        var codec = new AppliedSnapshotCodec<DeclaredWorkloadProviders>(new WorkloadProvidersDescriptor(configuration), WorkloadProvidersDescriptor.Bind);
        return codec.Declare(configuration.GetSection("Managed:WorkloadProviders"), "Managed:WorkloadProviders");
    }

    private static AppliedSnapshotDeclared DeclareSelection(string section)
    {
        var configuration = Json($$"""{ "Managed": { "WorkloadOrchestrator": {{section}} } }""");
        var codec = new AppliedSnapshotCodec<DeclaredWorkloadOrchestrator>(new WorkloadOrchestratorDescriptor(), WorkloadOrchestratorDescriptor.Bind);
        return codec.Declare(configuration.GetSection("Managed:WorkloadOrchestrator"), "Managed:WorkloadOrchestrator");
    }

    [Fact]
    public void A_full_declaration_of_every_provider_is_accepted_and_its_secrets_may_come_by_file_or_reference()
    {
        var declared = DeclareProviders(
            """
            {
              "Docker": {
                "SocketUri": "unix:///var/run/docker.sock", "GatewayUrl": "ws://reeve:5000",
                "RegistryCredentials": [
                  { "HostPattern": "registry.test", "Username": "deploy", "Token": "inline-token", "AuthType": "bearer" },
                  { "HostPattern": "other.test", "Username": "deploy", "Token_REF": "vault://registry/other" }
                ]
              },
              "Kubernetes": { "Namespace": "reeve", "ConnectionMode": "remoteKubeconfig", "Kubeconfig_FILE": "/run/secrets/kubeconfig", "DefaultStorageClassName": "fast" },
              "Manual": { "ExternalGatewayUrl": "wss://reeve.example.test" }
            }
            """);

        declared.Problems.Should().BeEmpty();
        declared.Sha.Should().NotBeNullOrEmpty();
        declared.Forms.Select(form => form.Display).Should().BeEquivalentTo(
            ["Docker:RegistryCredentials:0:Token", "Docker:RegistryCredentials:1:Token", "Kubernetes:Kubeconfig"]);
    }

    [Fact]
    public void A_provider_is_configured_exactly_when_its_key_is_declared()
    {
        var declared = DeclareProviders("""{ "Manual": { "ExternalGatewayUrl": "wss://reeve.example.test" } }""");
        var record = declared.Tree!.Deserialize<DeclaredWorkloadProviders>(AppliedSnapshotJson.Options)!;

        ManagedWorkloadProjection.ConfiguredProviders(record).Should().BeEquivalentTo([ManualProvider.Id]);
        ManagedWorkloadProjection.Entries(record).Keys.Should().BeEquivalentTo([ManualProvider.Id]);
    }

    [Fact]
    public void A_provider_declared_with_an_empty_value_counts_as_declared()
    {
        var declared = DeclareProviders("""{ "Manual": { "ExternalGatewayUrl": "" }, "Docker": { "SocketUri": "" } }""");
        var record = declared.Tree!.Deserialize<DeclaredWorkloadProviders>(AppliedSnapshotJson.Options)!;

        declared.Problems.Should().BeEmpty();
        ManagedWorkloadProjection.ConfiguredProviders(record).Should().BeEquivalentTo([ManualProvider.Id, DockerProvider.Id]);
    }

    [Theory]
    [InlineData("Manual")]
    [InlineData("Docker")]
    [InlineData("Kubernetes")]
    public void A_provider_declared_as_an_empty_object_is_refused_naming_it_because_the_configuration_cannot_carry_it(string provider)
    {
        var declared = DeclareProviders(provider == "Manual"
            ? """{ "Manual": {} }"""
            : $$"""{ "{{provider}}": {}, "Manual": { "ExternalGatewayUrl": "wss://x.test" } }""");

        declared.Problems.Should().ContainSingle().Which.Should().StartWith(provider);
        declared.Sha.Should().BeNull();
    }

    [Fact]
    public void A_section_with_no_provider_is_refused()
    {
        DeclareProviders("""{ "Unknown": {} }""").Problems.Should().NotBeEmpty();
    }

    [Fact]
    public void A_registry_credential_without_a_token_in_any_form_is_refused_while_a_reference_is_enough()
    {
        var without = DeclareProviders("""{ "Docker": { "RegistryCredentials": [ { "HostPattern": "r.test", "Username": "u" } ] } }""");
        var byReference = DeclareProviders("""{ "Docker": { "RegistryCredentials": [ { "HostPattern": "r.test", "Username": "u", "Token_REF": "vault://r" } ] } }""");

        without.Problems.Should().ContainSingle().Which.Should().Contain("RegistryCredentials:0:Token");
        byReference.Problems.Should().BeEmpty();
    }

    [Fact]
    public void A_secret_declared_in_two_forms_is_refused()
    {
        var declared = DeclareProviders("""{ "Kubernetes": { "Kubeconfig": "inline", "Kubeconfig_REF": "vault://kubeconfig" } }""");

        declared.Problems.Should().NotBeEmpty();
    }

    [Fact]
    public void The_selection_needs_an_explicit_provider_the_build_compiles_in()
    {
        DeclareSelection("""{ "Provider": "kubernetes" }""").Problems.Should().BeEmpty();
        DeclareSelection("""{ "Provider": "KUBERNETES" }""").Problems.Should().BeEmpty();
        DeclareSelection("""{ "AllowUnpinnedImages": true }""").Problems.Should().ContainSingle().Which.Should().Contain("Provider is required");
        DeclareSelection("""{ "Provider": "automatic" }""").Problems.Should().ContainSingle().Which.Should().Contain("automatic");
        DeclareSelection("""{ "Provider": "nomad" }""").Problems.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Orchestrator", "ProbeResultMaxAgeMinutes", """{ "Provider": "docker", "ProbeResultMaxAgeMinutes": 30 }""")]
    [InlineData("Providers", "ProbeImage", """{ "Docker": { "ProbeImage": "mirror.test/probe:1" } }""")]
    [InlineData("Providers", "ProbeImage", """{ "Kubernetes": { "Namespace": "reeve", "ProbeImage": "mirror.test/probe:1" } }""")]
    public void A_managed_file_still_declaring_ProbeImage_or_ProbeResultMaxAgeMinutes_is_invalid_naming_the_key(string feature, string key, string section)
    {
        var status = feature == "Orchestrator"
            ? DeclarationStatus<DeclaredWorkloadOrchestrator>(new WorkloadOrchestratorDescriptor(), "WorkloadOrchestrator", section)
            : DeclarationStatus<DeclaredWorkloadProviders>(new WorkloadProvidersDescriptor(Json($$"""{ "Managed": { "WorkloadProviders": {{section}} } }""")), "WorkloadProviders", section);

        status.Sha.Should().BeNull();
        status.Error.Should().Contain($"{key} is not a setting of");
    }

    private static DeclaredSnapshotStatus DeclarationStatus<TConfig>(IAppliedSnapshotDescriptor<TConfig> descriptor, string section, string declared)
        where TConfig : class
    {
        var configuration = Json($$"""{ "Managed": { "{{section}}": {{declared}} } }""");
        var declaration = new AppliedSnapshotDeclaration<TConfig>(
            descriptor, new AppliedSnapshotCodec<TConfig>(descriptor, c => c.Get<TConfig>()), configuration, ManagedDirectoryState.None,
            new EphemeralDataProtectionProvider(), Substitute.For<ISecretResolver>(), Substitute.For<IKnownSecretRegistry>(),
            new AppliedSnapshotIssues(Substitute.For<IManagedConfigurationReporter>()), AppliedSnapshotPassBudget.Default, new FakeTimeProvider(),
            NullLogger.Instance);

        declaration.Start();

        return declaration.Status();
    }

    [Fact]
    public void A_mirror_with_an_empty_side_is_refused()
    {
        DeclareSelection("""{ "Provider": "docker", "Mirrors": [ { "MatchRegistry": "docker.io", "MirrorRegistry": " " } ] }""").Problems
            .Should().ContainSingle().Which.Should().Contain("Mirrors:0:MirrorRegistry");
    }

    [Fact]
    public void The_selection_reads_with_the_defaults_for_what_is_not_declared()
    {
        var declared = DeclareSelection("""{ "Provider": "Manual" }""");
        var selection = ManagedWorkloadProjection.Selection(declared.Tree!.Deserialize<DeclaredWorkloadOrchestrator>(AppliedSnapshotJson.Options)!);

        selection.Provider.Should().Be(ManualProvider.Id);
        selection.AllowUnpinnedImages.Should().BeTrue();
        selection.Mirrors.Should().BeEmpty();
    }

    [Fact]
    public void A_declared_false_for_unpinned_images_stays_false()
    {
        var declared = DeclareSelection("""{ "Provider": "Manual", "AllowUnpinnedImages": false }""");
        var selection = ManagedWorkloadProjection.Selection(declared.Tree!.Deserialize<DeclaredWorkloadOrchestrator>(AppliedSnapshotJson.Options)!);

        selection.AllowUnpinnedImages.Should().BeFalse();
    }

    [Fact]
    public void A_declared_kubernetes_entry_projects_onto_the_library_document_with_the_library_names()
    {
        var record = DeclareProviders(
            """{ "Kubernetes": { "Namespace": "reeve", "ConnectionMode": "remoteKubeconfig", "Kubeconfig": "cfg", "AllowUnsupportedOverrides": true, "GatewayUrl": "ws://g.test" } }""")
            .Tree!.Deserialize<DeclaredWorkloadProviders>(AppliedSnapshotJson.Options)!;

        var entry = ManagedWorkloadProjection.Entries(record)[KubernetesProvider.Id];

        entry.GetProperty("namespace").GetString().Should().Be("reeve");
        entry.GetProperty("connectionMode").GetString().Should().Be("remoteKubeconfig");
        entry.GetProperty("kubeconfig").GetString().Should().Be("cfg");
        entry.GetProperty("allowUnsupportedOverrides").GetBoolean().Should().BeTrue();
        entry.GetProperty("gatewayUrl").GetString().Should().Be("ws://g.test");
    }
}
