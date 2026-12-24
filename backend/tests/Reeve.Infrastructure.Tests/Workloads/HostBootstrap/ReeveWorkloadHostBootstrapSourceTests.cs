using System.Text.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Applications;
using NSubstitute;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class ReeveWorkloadHostBootstrapSourceTests
{
    private const string SecretName = "rw-0f8e1a52-env";
    private const string ValidManualUrl = "  wss://GW.Example:443/base/  ";
    private static readonly Guid InstanceId = Guid.Parse("0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44");
    private static readonly string CaPem = CreateCaPem();

    private static readonly string[] LibraryKeys =
        [ReeveBootstrapValueProvider.InstanceIdKey, ReeveBootstrapValueProvider.SpecHashKey];

    public static TheoryData<string> Providers() => new(DockerProvider.Id.Value, KubernetesProvider.Id.Value, ManualProvider.Id.Value);

    public static TheoryData<string, string> ProvidersByRow()
    {
        var data = new TheoryData<string, string>();
        string[] rows =
        [
            "{}",
            """{"provider":"manual"}""",
            """{"provider":"manual","providers":{"manual":{"externalGatewayUrl":"   "}}}""",
            """{"provider":"manual","providers":{"manual":{"externalGatewayUrl":"not a url"}}}""",
            """{"provider":"manual","providers":{"manual":{"externalGatewayUrl":"ftp://gw.example"}}}""",
        ];
        foreach (var provider in new[] { DockerProvider.Id, KubernetesProvider.Id, ManualProvider.Id })
        {
            foreach (var row in rows)
            {
                data.Add(provider.Value, row);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task The_runtime_answer_plus_the_library_keys_is_exactly_what_a_manifest_may_reference(string provider)
    {
        var answer = await Source().GetAsync(Request(WorkloadProviderId.Parse(provider), WorkloadBootstrapAudience.Runtime));

        var answered = answer.Values.Keys.Concat(LibraryKeys);
        var referable = new ReeveManifestExtensionValidator().BootstrapKeys.Concat(LibraryKeys);
        answered.Should().BeEquivalentTo(referable);
        answer.Values.Keys.Should().NotContain(LibraryKeys);
    }

    [Fact]
    public async Task The_hand_applied_answer_carries_the_same_keys_as_the_runtime_one()
    {
        var source = Source(ManualRow(ValidManualUrl));

        var runtime = await source.GetAsync(Request(DockerProvider.Id, WorkloadBootstrapAudience.Runtime));
        var handApplied = await source.GetAsync(Request(ManualProvider.Id, WorkloadBootstrapAudience.HandApplied));

        handApplied.Refusal.Should().BeNull();
        handApplied.Values.Keys.Should().BeEquivalentTo(runtime.Values.Keys);
    }

    [Theory]
    [InlineData(WorkloadBootstrapAudience.Runtime)]
    [InlineData(WorkloadBootstrapAudience.HandApplied)]
    public async Task The_same_request_gets_the_same_answer(WorkloadBootstrapAudience audience)
    {
        var source = Source(ManualRow(ValidManualUrl));
        var request = Request(ManualProvider.Id, audience, ApiSchema("3"));

        var first = await source.GetAsync(request);
        var second = await source.GetAsync(request);

        Shape(second).Should().Equal(Shape(first));
        second.HostEnv.Should().BeEquivalentTo(first.HostEnv);
        second.ProvisionedCredentials.Should().BeEquivalentTo(first.ProvisionedCredentials);
    }

    [Theory]
    [MemberData(nameof(ProvidersByRow))]
    public async Task The_runtime_audience_never_refuses(string provider, string row)
    {
        var answer = await Source(row).GetAsync(Request(WorkloadProviderId.Parse(provider), WorkloadBootstrapAudience.Runtime));

        answer.Refusal.Should().BeNull();
        answer.Values.Should().HaveCount(new ReeveManifestExtensionValidator().BootstrapKeys.Count);
    }

    [Theory]
    [InlineData(true, "ws://127.0.0.1:9080")]
    [InlineData(false, "ws://reeve-backend:8080")]
    public async Task A_Docker_workload_gets_the_gateway_address_of_its_network(bool hostNetwork, string expectedBase)
    {
        var request = Request(DockerProvider.Id, WorkloadBootstrapAudience.Runtime) with { HostNetwork = hostNetwork };

        var answer = await Source(publishedPort: 9080).GetAsync(request);

        answer.Values["gatewayUrl"].Should().Be(BootstrapValue.Literal($"{expectedBase}/ws/workloads/{InstanceId:D}"));
    }

    [Theory]
    [InlineData("""{"provider":"manual"}""")]
    [InlineData("""{"provider":"manual","providers":{"manual":{"externalGatewayUrl":"   "}}}""")]
    public async Task A_blank_manual_url_renders_a_null_gateway_at_runtime_as_the_reference_does(string row)
    {
        var answer = await Source(row).GetAsync(Request(ManualProvider.Id, WorkloadBootstrapAudience.Runtime));

        answer.Values["gatewayUrl"].Should().Be(BootstrapValue.Literal(null));
        answer.Values["backendBaseUrl"].Should().Be(BootstrapValue.Literal(null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("gw.example")]
    public async Task The_hand_applied_audience_refuses_an_invalid_manual_url_with_the_validation_error(string? url)
    {
        var answer = await Source(ManualRow(url)).GetAsync(Request(ManualProvider.Id, WorkloadBootstrapAudience.HandApplied));

        var verdict = ExternalGatewayUrlValidation.Validate(url);
        verdict.Ok.Should().BeFalse();
        answer.Refusal.Should().Be(verdict.FirstError);
        answer.Values.Should().BeEmpty();
    }

    [Fact]
    public async Task The_hand_applied_gateway_is_the_normalised_manual_url_whatever_the_providers_own_url()
    {
        var row = $$"""{"provider":"docker","providers":{"docker":{"gatewayUrl":"ws://docker-override:1234"},"manual":{"externalGatewayUrl":"{{ValidManualUrl}}"} } }""";
        var source = Source(row);

        var answer = await source.GetAsync(Request(DockerProvider.Id, WorkloadBootstrapAudience.HandApplied));
        var runtime = await source.GetAsync(Request(DockerProvider.Id, WorkloadBootstrapAudience.Runtime));

        var normalised = ExternalGatewayUrlValidation.Validate(ValidManualUrl).NormalizedUrl;
        normalised.Should().NotBe(ValidManualUrl);
        answer.Values["backendBaseUrl"].Should().Be(BootstrapValue.Literal(normalised));
        answer.Values["gatewayUrl"].Should().Be(BootstrapValue.Literal(WorkloadGatewayRoute.Compose(normalised, InstanceId)));
        runtime.Values["gatewayUrl"].Should().NotBe(answer.Values["gatewayUrl"]);
    }

    [Theory]
    [InlineData(WorkloadBootstrapAudience.Runtime)]
    [InlineData(WorkloadBootstrapAudience.HandApplied)]
    public async Task The_token_rides_the_credential_id_stored_specs_carry_under_the_env_name(WorkloadBootstrapAudience audience)
    {
        const string storedCredentialId = "gateway-token";
        const string tokenEnvName = "REEVE_WORKLOAD_TOKEN";

        var answer = await Source(ManualRow(ValidManualUrl)).GetAsync(Request(ManualProvider.Id, audience));

        answer.Values["workloadToken"].Kind.Should().Be(ResolvedEnvKind.SecretRef);
        answer.Values["workloadToken"].CredentialId.Should().Be(storedCredentialId);
        answer.ProvisionedCredentials.Should().ContainSingle()
            .Which.Should().Be(new ProvisionedCredential(storedCredentialId, tokenEnvName));
    }

    [Theory]
    [InlineData(WorkloadBootstrapAudience.Runtime)]
    [InlineData(WorkloadBootstrapAudience.HandApplied)]
    public async Task A_pool_workload_is_given_its_pool_id_and_its_pool_token_in_place_of_a_gateway_token(WorkloadBootstrapAudience audience)
    {
        var pools = new FixedPluginPoolWorkloads()
            .With(InstanceId, new PluginPoolWorkload(true, new PluginPoolOfWorkload("garage", "protected")));

        var answer = await Source(ManualRow(ValidManualUrl), pools: pools).GetAsync(Request(ManualProvider.Id, audience, ApiSchema("3")));

        answer.Refusal.Should().BeNull();
        answer.HostEnv.Should().ContainSingle(e => e.Name == PluginPoolApplication.PoolIdEnv)
            .Which.Should().Match<ResolvedEnvVar>(e => e.Kind == ResolvedEnvKind.Literal && e.Value == "garage");
        answer.HostEnv.Should().Contain(e => e.Name == ReeveHostEnv.ApiSchemaEnv);
        answer.HostEnv.Should().ContainSingle(e => e.Name == PluginPoolApplication.PoolTokenEnv)
            .Which.Should().Be(new ResolvedEnvVar
            {
                Name = PluginPoolApplication.PoolTokenEnv,
                Kind = ResolvedEnvKind.SecretRef,
                SecretRef = SecretName,
                CredentialId = PluginPoolApplication.PoolTokenCredential,
            });
        answer.ProvisionedCredentials.Should().ContainSingle()
            .Which.Should().Be(new ProvisionedCredential(PluginPoolApplication.PoolTokenCredential, PluginPoolApplication.PoolTokenEnv));
    }

    [Theory]
    [InlineData(WorkloadBootstrapAudience.Runtime)]
    [InlineData(WorkloadBootstrapAudience.HandApplied)]
    public async Task A_pool_workload_whose_pool_is_gone_is_refused_with_the_text_that_names_the_remedy(WorkloadBootstrapAudience audience)
    {
        var pools = new FixedPluginPoolWorkloads().With(InstanceId, PluginPoolWorkload.PoolGone);

        var answer = await Source(ManualRow(ValidManualUrl), pools: pools).GetAsync(Request(ManualProvider.Id, audience));

        answer.Refusal.Should().Be(PluginPoolWorkload.PoolGoneText);
    }

    [Theory]
    [InlineData(WorkloadBootstrapAudience.Runtime)]
    [InlineData(WorkloadBootstrapAudience.HandApplied)]
    public async Task The_media_plane_workload_is_given_its_password_in_place_of_a_gateway_token(WorkloadBootstrapAudience audience)
    {
        var instances = Substitute.For<IWorkloadInstanceRepository>();
        instances.GetByIdAsync(InstanceId, Arg.Any<CancellationToken>()).Returns(WorkloadInstance.Create(
            InstanceId, Guid.NewGuid(), MediaPlaneApplication.TypeId, MediaPlaneApplication.WorkloadId, DateTimeOffset.UnixEpoch));

        var answer = await Source(ManualRow(ValidManualUrl), instances: instances).GetAsync(Request(ManualProvider.Id, audience));

        answer.Refusal.Should().BeNull();
        answer.HostEnv.Should().ContainSingle(e => e.Name == MediaPlaneApplication.PasswordEnv)
            .Which.Should().Be(new ResolvedEnvVar
            {
                Name = MediaPlaneApplication.PasswordEnv,
                Kind = ResolvedEnvKind.SecretRef,
                SecretRef = SecretName,
                CredentialId = MediaPlaneApplication.PasswordCredential,
            });
        answer.ProvisionedCredentials.Should().ContainSingle()
            .Which.Should().Be(new ProvisionedCredential(MediaPlaneApplication.PasswordCredential, MediaPlaneApplication.PasswordEnv));
    }

    [Fact]
    public async Task A_workload_of_no_pool_carries_no_pool_id()
    {
        var answer = await Source(ManualRow(ValidManualUrl)).GetAsync(Request(ManualProvider.Id, WorkloadBootstrapAudience.Runtime, ApiSchema("3")));

        answer.HostEnv.Should().NotContain(e => e.Name == PluginPoolApplication.PoolIdEnv || e.CredentialId != null);
        answer.ProvisionedCredentials.Should().NotContain(c => c.CredentialId == PluginPoolApplication.PoolTokenCredential);
    }

    public static TheoryData<WorkloadBootstrapAudience, string> AudiencesByProvider() => new()
    {
        { WorkloadBootstrapAudience.Runtime, DockerProvider.Id.Value },
        { WorkloadBootstrapAudience.Runtime, KubernetesProvider.Id.Value },
        { WorkloadBootstrapAudience.HandApplied, DockerProvider.Id.Value },
        { WorkloadBootstrapAudience.HandApplied, KubernetesProvider.Id.Value },
    };

    [Theory]
    [MemberData(nameof(AudiencesByProvider))]
    public async Task A_declared_api_schema_is_forced_as_env(WorkloadBootstrapAudience audience, string provider)
    {
        var answer = await Source(ManualRow(ValidManualUrl))
            .GetAsync(Request(WorkloadProviderId.Parse(provider), audience, ApiSchema("3")));

        answer.HostEnv.Should().ContainSingle(e => e.Name == ReeveHostEnv.ApiSchemaEnv)
            .Which.Should().Match<ResolvedEnvVar>(e => e.Kind == ResolvedEnvKind.Literal && e.Value == "3");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task An_undeclared_api_schema_forces_no_env(string? apiSchema)
    {
        var extensions = apiSchema is null ? WorkloadExtensions.None : ApiSchema(apiSchema);

        var answer = await Source().GetAsync(Request(DockerProvider.Id, WorkloadBootstrapAudience.Runtime, extensions));

        answer.HostEnv.Should().BeEmpty();
    }

    [Theory]
    [InlineData(WorkloadBootstrapAudience.Runtime)]
    [InlineData(WorkloadBootstrapAudience.HandApplied)]
    public async Task No_workload_host_key_is_answered_even_when_one_is_declared(WorkloadBootstrapAudience audience)
    {
        var answer = await Source(ManualRow(ValidManualUrl)).GetAsync(Request(ManualProvider.Id, audience));

        answer.Values.Keys.Should().NotContain(k => k.StartsWith("workloadHost", StringComparison.Ordinal));
    }

    [Fact]
    public void The_library_keys_are_added_over_the_host_keys_for_a_direct_render()
    {
        var hostKeys = ReeveBootstrapValueProvider.Resolve(new ReeveBootstrapInputs { InstanceId = InstanceId });

        var all = ReeveBootstrapValueProvider.WithLibraryKeys(hostKeys, InstanceId);

        all.Keys.Should().BeEquivalentTo(hostKeys.Keys.Concat(LibraryKeys));
        Guid.Parse(all[ReeveBootstrapValueProvider.InstanceIdKey].Value!).Should().Be(InstanceId);
        all[ReeveBootstrapValueProvider.SpecHashKey].Kind.Should().Be(ResolvedEnvKind.SpecHash);
        hostKeys.Keys.Should().NotContain(LibraryKeys);
    }

    [Fact]
    public async Task The_host_bootstrap_answers_the_trusted_ca_key_as_a_literal_and_empty_when_unset()
    {
        var configured = await Source(trustedCaCertificates: Options.Create(new TlsOptions { TrustedCaCertificates = CaPem }))
            .GetAsync(Request(DockerProvider.Id, WorkloadBootstrapAudience.Runtime));
        var empty = await Source().GetAsync(Request(DockerProvider.Id, WorkloadBootstrapAudience.Runtime));

        configured.Values["trustedCaCertificates"].Kind.Should().Be(ResolvedEnvKind.Literal);
        configured.Values["trustedCaCertificates"].Value.Should().NotBeEmpty().And.NotContain("\n");
        empty.Values["trustedCaCertificates"].Kind.Should().Be(ResolvedEnvKind.Literal);
        empty.Values["trustedCaCertificates"].Value.Should().BeEmpty();
    }

    [Fact]
    public void The_ca_bundle_is_normalized_and_invalid_or_oversized_configuration_is_refused_by_name()
    {
        var normalized = TlsOptions.Normalize(CaPem.Replace("\n", "", StringComparison.Ordinal));
        var invalid = new TlsOptionsValidator().Validate(null, new TlsOptions { TrustedCaCertificates = "not pem" });
        var oversized = new TlsOptionsValidator().Validate(null,
            new TlsOptions { TrustedCaCertificates = string.Join("\n", Enumerable.Repeat(CaPem, 900)) });

        normalized.Should().Contain("\\n").And.NotContain("\n");
        invalid.Failed.Should().BeTrue();
        invalid.FailureMessage.Should().Contain("Tls__TrustedCaCertificates");
        oversized.Failed.Should().BeTrue();
        oversized.FailureMessage.Should().Contain("Tls__TrustedCaCertificates");
    }

    private static IEnumerable<string> Shape(WorkloadHostBootstrapResult result)
        => result.Values.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key}|{kv.Value.Kind}|{kv.Value.Value}|{kv.Value.SecretRefName}|{kv.Value.CredentialId}");

    private static string ManualRow(string? url) => url is null
        ? """{"provider":"docker"}"""
        : JsonSerializer.Serialize(new { provider = "docker", providers = new { manual = new { externalGatewayUrl = url } } });

    private static WorkloadExtensions ApiSchema(string apiSchema) => new()
    {
        ByNamespace = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["reeve"] = JsonSerializer.SerializeToElement(new { apiSchema }),
        },
    };

    private static WorkloadHostBootstrapRequest Request(
        WorkloadProviderId provider, WorkloadBootstrapAudience audience, WorkloadExtensions? extensions = null) => new()
    {
        InstanceId = InstanceId,
        Provider = provider,
        WorkloadName = "controller",
        Extensions = extensions ?? WorkloadExtensions.None,
        HealthMode = WorkloadHealthMode.Container,
        DeclaredKeys = new HashSet<string>(
            new ReeveManifestExtensionValidator().BootstrapKeys.Concat(LibraryKeys).Append("workloadHost:bridge"),
            StringComparer.Ordinal),
        SecretName = SecretName,
        Audience = audience,
    };

    private static ReeveWorkloadHostBootstrapSource Source(
        string row = GatewaySettingsRowData.DockerRow,
        IOptions<TlsOptions>? trustedCaCertificates = null,
        IPluginPoolWorkloads? pools = null,
        IWorkloadInstanceRepository? instances = null,
        int? publishedPort = null)
    {
        var gateway = new GatewayBaseUrlBuilder(Options.Create(new GatewayEndpointOptions
        {
            BackendNamespace = "reeve-backend",
            BackendPublishedPort = publishedPort,
        }));
        return new ReeveWorkloadHostBootstrapSource(
            GatewaySettingsDoubles.Json(row), gateway,
            trustedCaCertificates ?? Options.Create(new TlsOptions()),
            pools ?? new FixedPluginPoolWorkloads(),
            instances ?? Substitute.For<IWorkloadInstanceRepository>());
    }

    private static string CreateCaPem()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Reeve Test CA", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.ExportCertificatePem();
    }
}
