using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.Preview;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Abstractions.Preview;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Rendering;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core;
using Reeve.Workloads.Core.Rendering;
using Reeve.Workloads.Core.Update;
using Reeve.Workloads.DependencyInjection;
using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Manifest;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Docker.Rendering;
using Reeve.Workloads.Providers.Kubernetes.Rendering;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class HostBootstrapChainGoldenTests
{
    private const string GroupId = "acme.zwave";
    private const string SourceKey = "local";
    private const string FromVersion = "1.0.0";
    private const string ToVersion = "1.1.0";
    private const string Pinned = "BackendNamespace=reeve-backend";
    private static readonly Guid GroupInstance = Guid.Parse("5b0c1f7e-2a44-4c1e-9d3a-7e6f1a2b3c4d");
    private static readonly Guid ControllerId = Guid.Parse("0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44");
    private static readonly Guid BridgeId = Guid.Parse("7c3d2e19-81b5-4f0a-a6d4-2b9e8c1f5a37");
    private static readonly Guid IntentId = Guid.Parse("c1a9e4d2-3f6b-4a8c-9e2d-5b7f0a1c3e68");
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private sealed record Scenario(string Row, string Deployment, string Gateway = Pinned);

    private static readonly string BothWorkloads = Deployment(Controller(), Bridge());

    private static readonly Dictionary<string, Scenario> RuntimeScenarios = new(StringComparer.Ordinal)
    {
        ["docker"] = new(GatewaySettingsRowData.DockerRow, BothWorkloads),
        ["docker, url override"] = new(GatewaySettingsRowData.DockerUrlOverrideRow, BothWorkloads),
        ["docker, reads manual's url"] = new(GatewaySettingsRowData.DockerManualUrlRow, BothWorkloads),
        ["kubernetes"] = new(GatewaySettingsRowData.KubernetesRow, BothWorkloads),
        ["kubernetes, namespace from the row"] = new(
            GatewaySettingsRowData.KubernetesNamespaceRow, BothWorkloads, "BackendNamespace= "),
        ["manual effective"] = new(GatewaySettingsRowData.ManualUrlRow, BothWorkloads),
        ["manual effective, no url"] = new(GatewaySettingsRowData.ManualRow, BothWorkloads),
        ["docker, no apiSchema"] = new(
            GatewaySettingsRowData.DockerRow, Deployment(Controller(apiSchema: false), Bridge())),
        ["docker, no workloadToken"] = new(
            GatewaySettingsRowData.DockerRow, Deployment(Controller(token: false), Bridge())),
        ["docker, no workloadHost"] = new(
            GatewaySettingsRowData.DockerRow, Deployment(Controller(sibling: false), Bridge())),
        ["kubernetes, no apiSchema"] = new(
            GatewaySettingsRowData.KubernetesRow, Deployment(Controller(apiSchema: false), Bridge())),
        ["docker, heartbeat 45"] = new(
            GatewaySettingsRowData.DockerRow, Deployment(Controller(heartbeat: 45), Bridge())),
    };

    private sealed record Update(Scenario Scenario, string Previous, bool BridgeRowExists);

    private static readonly Dictionary<string, Update> PlannerScenarios = new(StringComparer.Ordinal)
    {
        ["docker, in place"] = new(
            new(GatewaySettingsRowData.DockerRow, Deployment(Controller(digest: 'b', apiSchema: true), Bridge(digest: 'd'))),
            Deployment(Controller(apiSchema: false), Bridge()),
            BridgeRowExists: true),
        ["kubernetes, in place"] = new(
            new(GatewaySettingsRowData.KubernetesRow, Deployment(Controller(digest: 'b'), Bridge(digest: 'd'))),
            BothWorkloads,
            BridgeRowExists: true),
        ["docker, added workload"] = new(
            new(GatewaySettingsRowData.DockerRow, Deployment(Controller(digest: 'b', sibling: true), Bridge())),
            Deployment(Controller(sibling: false)),
            BridgeRowExists: false),
    };

    private static readonly Scenario HandApplied = new(
        GatewaySettingsRowData.HandAppliedRow, BothWorkloads);

    public static TheoryData<string> RuntimeRows() => new(RuntimeScenarios.Keys);

    public static TheoryData<string> PlannerRows() => new(PlannerScenarios.Keys);

    [Theory]
    [MemberData(nameof(RuntimeRows))]
    public async Task The_reconcile_pass_renders_the_stored_spec(string row)
    {
        var scenario = RuntimeScenarios[row];
        using var chain = Chain.Build(scenario, new() { [FromVersion] = scenario.Deployment }, bridgeRow: true);
        var recorded = new StringBuilder();

        foreach (var instance in chain.Instances.Rows)
        {
            recorded.Append(Record(await chain.RenderRuntimeAsync(instance)));
        }

        Golden.Check($"runtime: {row}", recorded.ToString());
    }

    [Theory]
    [MemberData(nameof(PlannerRows))]
    public async Task The_planner_renders_the_stored_target_and_rollback(string row)
    {
        var update = PlannerScenarios[row];
        using var chain = Chain.Build(
            update.Scenario,
            new() { [FromVersion] = update.Previous, [ToVersion] = update.Scenario.Deployment },
            update.BridgeRowExists);

        var plan = await chain.PlanAsync();
        var recorded = new StringBuilder();
        foreach (var (workloadId, target) in plan.TargetSpecs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            recorded.Append("target ").Append(Record(target));
            if (plan.PreviousSpecs.TryGetValue(workloadId, out var previous))
            {
                recorded.Append("previous ").Append(Record(previous));
            }
        }

        Golden.Check($"planner: {row}", recorded.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_artifact_render_bakes_the_stored_spec(bool revealToken)
    {
        using var chain = Chain.Build(HandApplied, new() { [FromVersion] = HandApplied.Deployment }, bridgeRow: true);

        var result = await chain.ArtifactService.RenderAsync(
            ControllerId, WorkloadArtifactFormatId.Parse("compose"), revealToken, actorUserId: null);

        result.Outcome.Should().Be(WorkloadArtifactRenderOutcome.Success);
        Golden.Check($"artifact: reveal {revealToken}", RecordCaptured(chain.Renderers));
    }

    [Fact]
    public async Task The_env_artifact_carries_the_trusted_ca_as_a_single_line_value()
    {
        var certificate = CreateCertificate();
        using var chain = Chain.Build(HandApplied, new() { [FromVersion] = Deployment(Controller(trustedCa: true), Bridge()) }, bridgeRow: true,
            trustedCaCertificates: certificate);

        var result = await chain.ArtifactService.RenderAsync(
            ControllerId, WorkloadArtifactFormatId.Parse("env"), false, actorUserId: null);

        result.Outcome.Should().Be(WorkloadArtifactRenderOutcome.Success);
        var content = chain.Renderers.Calls.Select(call => call.Artifact.PrimaryContent)
            .Single(text => text.Contains("REEVE_TRUSTED_CA_CERTIFICATES=", StringComparison.Ordinal));
        content.Should().Contain("\\n").And.NotContain("\n-----");
    }

    [Fact]
    public async Task Hosts_with_different_trusted_ca_lists_hash_a_declaring_workload_alike_and_each_renders_its_own_list()
    {
        var first = CreateCertificate();
        var second = CreateCertificate();
        var declaring = Deployment(Controller(trustedCa: true), Bridge());
        var undeclared = Deployment(Controller(), Bridge());

        async Task<WorkloadDesiredSpec> Render(string deployment, string? list)
        {
            using var chain = Chain.Build(
                HandApplied, new() { [FromVersion] = deployment }, bridgeRow: true, trustedCaCertificates: list);
            var instance = chain.Instances.Rows.Single(row => row.Id == ControllerId);
            return await chain.RenderRuntimeAsync(instance);
        }

        var onFirst = await Render(declaring, first);
        var onSecond = await Render(declaring, second);
        var onEmpty = await Render(declaring, null);
        var without = await Render(undeclared, first);

        onFirst.SpecHash.Should().Be(onSecond.SpecHash).And.Be(onEmpty.SpecHash).And.Be(without.SpecHash);
        string Delivered(WorkloadDesiredSpec spec) => spec.Env.Single(e => e.Name == "REEVE_TRUSTED_CA_CERTIFICATES").Value!;
        Delivered(onFirst).Should().Be(TlsOptions.Normalize(first)).And.NotBe(Delivered(onSecond));
        Delivered(onSecond).Should().Be(TlsOptions.Normalize(second));
        Delivered(onEmpty).Should().BeEmpty();
    }

    [Fact]
    public async Task The_takeover_render_bakes_the_stored_spec()
    {
        using var chain = Chain.Build(HandApplied, new() { [FromVersion] = HandApplied.Deployment }, bridgeRow: true);
        var renderer = new WorkloadArtifactTakeoverRenderer(
            chain.ArtifactService, chain.Renderers, Substitute.For<IWorkloadAuditSink>(),
            NullLogger<WorkloadArtifactTakeoverRenderer>.Instance);

        await renderer.RenderTakeoverAsync(chain.Instances.Rows[0], CancellationToken.None);

        Golden.Check("artifact: takeover", RecordCaptured(chain.Renderers));
    }

    [Fact]
    public async Task The_install_preview_renders_the_stored_prospective_spec()
    {
        var scenario = RuntimeScenarios["docker"];
        using var chain = Chain.Build(scenario, new() { [FromVersion] = scenario.Deployment }, bridgeRow: true);
        var specs = new List<WorkloadDesiredSpec>();
        var preview = chain.Preview(scenario, specs);

        var result = await preview.GetPreflightAsync(Guid.Empty, FromVersion, DockerProvider.Id, parameters: null);

        result.Ok.Should().BeTrue();
        Golden.Check("preview", string.Concat(specs.Select(spec => Record(spec, syntheticIdentity: true))));
    }

    [Fact]
    public async Task The_install_preview_keeps_the_placeholder_gateway()
    {
        var scenario = RuntimeScenarios["docker"];
        using var chain = Chain.Build(scenario, new() { [FromVersion] = scenario.Deployment }, bridgeRow: true);
        var specs = new List<WorkloadDesiredSpec>();

        await chain.Preview(scenario, specs).GetPreflightAsync(Guid.Empty, FromVersion, DockerProvider.Id, parameters: null);

        specs.Should().NotBeEmpty();
        specs.Single(s => s.WorkloadId == "controller").Env.Single(e => e.Name == "REEVE_GATEWAY_URL").Value
            .Should().StartWith("wss://gateway.invalid/");
    }

    private static string Record(WorkloadDesiredSpec spec, bool syntheticIdentity = false)
    {
        string Show(string? value) => value is null
            ? "(null)"
            : syntheticIdentity
                ? value.Replace(spec.InstanceId.ToString("D"), "{instanceId}", StringComparison.Ordinal)
                    .Replace(spec.Inst8, "{inst8}", StringComparison.Ordinal)
                : value;

        var text = new StringBuilder();
        text.Append(spec.WorkloadId).Append(" on ").Append(spec.Provider)
            .Append(" hash=").AppendLine(syntheticIdentity ? "(synthetic)" : spec.SpecHash);
        foreach (var env in spec.Env)
        {
            text.Append("  ").Append(env.Name).Append(' ').Append(env.Kind).Append(' ');
            text.AppendLine(env.Kind switch
            {
                ResolvedEnvKind.SecretRef => "ref=" + Show(env.SecretRef),
                ResolvedEnvKind.SpecHash => "(the spec hash)",
                _ => "value=" + Show(env.Value),
            });
        }

        text.Append("  material=").AppendLine(string.Join(",", spec.SecretMaterial.Keys.Order(StringComparer.Ordinal)));
        return text.ToString();
    }

    private static string RecordCaptured(CapturingRegistry renderers)
        => string.Concat(renderers.Calls.Select(call => $"{call.Format} {Record(call.Spec)}"));

    private static string Deployment(params string[] workloads)
        => $$"""{"schemaVersion":1,"workloads":[{{string.Join(",", workloads)}}]}""";

    private static string Controller(
        int heartbeat = 30, bool apiSchema = true, bool token = true, bool sibling = true, char digest = 'a', bool trustedCa = false)
    {
        var env = new List<string>
        {
            Env("REEVE_GATEWAY_URL", "gatewayUrl"),
            Env("REEVE_BACKEND_URL", "backendBaseUrl"),
            Env("REEVE_INSTANCE_ID", "instanceId"),
            Env("REEVE_SPEC_HASH", "specHash"),
        };
        if (token)
        {
            env.Add(Env("REEVE_WORKLOAD_TOKEN", "workloadToken"));
        }

        if (trustedCa)
        {
            env.Add(Env("REEVE_TRUSTED_CA_CERTIFICATES", "trustedCaCertificates"));
        }

        if (sibling)
        {
            env.Add(Env("BRIDGE_HOST", "workloadHost:bridge"));
        }

        var schema = apiSchema ? ""","apiSchema":"3" """ : "";
        return $$"""
            {"id":"controller","displayName":"Controller",
             "image":{"ref":"ghcr.io/acme/controller","digest":"sha256:{{new string(digest, 64)}}"},
             "kind":"service","health":{"mode":"adapter-session","heartbeatSeconds":{{heartbeat}}},
             "env":[{{string.Join(",", env)}}],
             "extensions":{"reeve":{"protocol":{"version":"1","minSupported":"1"}{{schema}} } } }
            """;
    }

    private static string Bridge(char digest = 'c') => $$"""
        {"id":"bridge","displayName":"Bridge",
         "image":{"ref":"ghcr.io/acme/bridge","digest":"sha256:{{new string(digest, 64)}}"},
         "kind":"service","health":{"mode":"container"},
         "env":[{{Env("BRIDGE_TOKEN", "workloadToken")}}],
         "extensions":{"reeve":{"protocol":{"version":"1","minSupported":"1"} } } }
        """;

    private static string Env(string name, string key) => $$"""{"name":"{{name}}","from":"bootstrap:{{key}}"}""";

    private static DeploymentManifest Parse(string deploymentJson)
    {
        using var document = JsonDocument.Parse(deploymentJson);
        var manifest = DeploymentManifestParser.Parse(
            document.RootElement, ReeveManifestExtensionValidator.Registered, out var errors);
        errors.Should().BeEmpty();
        return manifest!;
    }

    private sealed class Chain : IDisposable
    {
        private readonly ServiceProvider root;
        private readonly IServiceScope scope;

        private Chain(ServiceProvider root, FakeInstances instances, CapturingRegistry renderers)
        {
            this.root = root;
            scope = root.CreateScope();
            Instances = instances;
            Renderers = renderers;
        }

        public FakeInstances Instances { get; }

        public CapturingRegistry Renderers { get; }

        public IWorkloadArtifactService ArtifactService => scope.ServiceProvider.GetRequiredService<IWorkloadArtifactService>();

        public static Chain Build(Scenario scenario, Dictionary<string, string> manifestsByVersion, bool bridgeRow, string? trustedCaCertificates = null)
        {
            var configuration = Configuration(scenario.Gateway);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddDataProtection();
            var builder = services.AddReeveWorkloads(configuration)
                .AddEngine().AddKubernetesProvider().AddDockerProvider().AddManualProvider();

            var instances = new FakeInstances();
            instances.Add(ControllerId, "controller");
            if (bridgeRow)
            {
                instances.Add(BridgeId, "bridge");
            }

            var renderers = new CapturingRegistry(new WorkloadArtifactRendererRegistry(new IWorkloadArtifactRenderer[]
            {
                new ComposeArtifactRenderer(), new EnvArtifactRenderer(), new HelmValuesArtifactRenderer(),
                new KubernetesArtifactRenderer(),
            }));

            var settingsSource = new Reeve.Workloads.Testing.InMemoryWorkloadOrchestratorSettingsSource(
                JsonSerializer.Deserialize<Reeve.Workloads.Abstractions.Contracts.WorkloadOrchestratorSettings>(scenario.Row));
            var identity = Substitute.For<IWorkloadInstallationIdentity>();
            identity.GetInstallationIdAsync(Arg.Any<CancellationToken>()).Returns("install-1");

            services.AddSingleton<IWorkloadOrchestratorSettingsSource>(settingsSource);
            services.AddSingleton(GatewaySettingsDoubles.Json(scenario.Row));
            services.AddSingleton<IWorkloadGroupManifestSource>(new FakeManifests(manifestsByVersion));
            services.AddSingleton<IWorkloadGroupRepository>(new FakeGroups());
            services.AddSingleton<IWorkloadInstanceRepository>(instances);
            services.AddSingleton(identity);
            services.AddSingleton<IWorkloadArtifactRendererRegistry>(renderers);
            services.AddSingleton(Substitute.For<IWorkloadAuditSink>());
            RegisterHostPorts(services, configuration, trustedCaCertificates);

            foreach (var missing in builder.FindMissingHostPorts())
            {
                services.AddSingleton(missing.Port, Substitute.For([missing.Port], null));
            }

            return new Chain(services.BuildServiceProvider(), instances, renderers);
        }

        private static void RegisterHostPorts(IServiceCollection services, IConfiguration configuration, string? trustedCaCertificates)
        {
            services.AddGatewayEndpointOptions(configuration);
            services.AddSingleton(Options.Create(new TlsOptions { TrustedCaCertificates = trustedCaCertificates }));
            services.AddScoped<IWorkloadHostBootstrapSource, ReeveWorkloadHostBootstrapSource>();
            var tokens = Substitute.For<IWorkloadTokenService>();
            tokens.MintAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
                .Returns(call => new WorkloadTokenMintResult(
                    "rwt_revealed",
                    new WorkloadTokenInfo(Guid.Empty, call.Arg<Guid>(), "rwt_reve", Now, null, null, true)));
            services.AddSingleton<IWorkloadCredentialPort>(new WorkloadCredentialPort(tokens));
        }

        public async Task<WorkloadDesiredSpec> RenderRuntimeAsync(WorkloadInstance instance)
        {
            var answer = await scope.ServiceProvider.GetRequiredService<IWorkloadReconcileInputsProvider>()
                .GetInputsAsync(instance);
            answer.Refusal.Should().BeNull();
            var inputs = answer.Inputs!;
            inputs.Should().NotBeNull();
            var resolved = WorkloadParameterResolver.Resolve(
                inputs.WorkloadManifest, inputs.ResolvedParameters, inputs.EffectiveProvider);
            return WorkloadDesiredSpecFactory.Compute(
                inputs.WorkloadManifest,
                inputs.Settings,
                resolved,
                inputs.Bootstrap,
                inputs.EffectiveProvider,
                inputs.Namer,
                instance.GroupInstanceId,
                instance.GroupId,
                instance.Id,
                inputs.InstallationId,
                inputs.ProductImages);
        }

        public async Task<WorkloadUpdatePlan> PlanAsync()
        {
            var port = typeof(GroupManifestUpdatePlanner).GetInterface("IWorkloadUpdatePlanner")!;
            var planner = scope.ServiceProvider.GetRequiredService(port);
            var build = port.GetMethod("BuildPlanAsync")!;
            var task = (Task<WorkloadUpdatePlan>)build.Invoke(
                planner, [GroupInstance, ToVersion, IntentId, null, null, null, CancellationToken.None])!;
            return await task;
        }

        public WorkloadInstallPreviewService Preview(Scenario scenario, List<WorkloadDesiredSpec> captured)
        {
            var services = scope.ServiceProvider;
            var release = Substitute.For<IWorkloadReleaseManifestSource>();
            release.TryGetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(new WorkloadReleaseManifest
                {
                    ManifestJson = $$"""{"pluginTypeId":"{{GroupId}}","deployment":{{scenario.Deployment}} }""",
                    PluginArtifactRegistryHost = "ghcr.io",
                });

            var real = services.GetRequiredService<IWorkloadProviderRegistry>();
            var registry = Substitute.For<IWorkloadProviderRegistry>();
            registry.Describe(Arg.Any<WorkloadProviderId>()).Returns(call => real.Describe(call.Arg<WorkloadProviderId>()));
            var provider = Substitute.For<IWorkloadProvider>();
            provider.Provider.Returns(DockerProvider.Id);
            provider.PreflightAsync(Arg.Do<WorkloadDesiredSpec>(captured.Add), Arg.Any<CancellationToken>())
                .Returns(WorkloadPreflightResult.Ok());
            registry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns(provider);

            return new WorkloadInstallPreviewService(
                release,
                services.GetRequiredService<IWorkloadOrchestratorSettingsService>(),
                registry,
                services.GetRequiredService<IWorkloadResourceNamerRegistry>(),
                Substitute.For<INetworkAttachmentEnumerationService>(),
                Substitute.For<INetworkAttachmentEvaluator>(),
                Options.Create(new ProductImageOptions()),
                Options.Create(new Reeve.Infrastructure.Configuration.TlsOptions()),
                GatewaySettingsDoubles.Answering(GatewaySettingsRow.Empty),
                new Reeve.Infrastructure.Workloads.HostBootstrap.GatewayBaseUrlBuilder(Options.Create(new Reeve.Infrastructure.Workloads.HostBootstrap.GatewayEndpointOptions()), () => null),
                NullLogger<WorkloadInstallPreviewService>.Instance);
        }

        public void Dispose()
        {
            scope.Dispose();
            root.Dispose();
        }

        private static IConfiguration Configuration(string gateway)
        {
            var values = gateway.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(pair => pair.Split('=', 2))
                .ToDictionary(kv => $"{GatewayEndpointOptions.SectionName}:{kv[0]}", kv => (string?)kv[1]);
            return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        }
    }

    private static string CreateCertificate()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=Reeve artifact test", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.ExportCertificatePem();
    }

    private sealed class CapturingRegistry(IWorkloadArtifactRendererRegistry inner) : IWorkloadArtifactRendererRegistry
    {
        public sealed record Call(WorkloadArtifactFormatId Format, WorkloadDesiredSpec Spec, RenderedWorkloadArtifact Artifact);

        public List<Call> Calls { get; } = [];

        public IReadOnlyCollection<WorkloadArtifactFormatId> SupportedFormats => inner.SupportedFormats;

        public IReadOnlyList<WorkloadArtifactFormatId> SelfContainedFormats => inner.SelfContainedFormats;

        public RenderedWorkloadArtifact Render(
            WorkloadArtifactFormatId format, WorkloadDesiredSpec spec, WorkloadArtifactRenderOptions options)
        {
            var artifact = inner.Render(format, spec, options);
            Calls.Add(new Call(format, spec, artifact));
            return artifact;
        }
    }

    private sealed class FakeManifests(Dictionary<string, string> byVersion) : IWorkloadGroupManifestSource
    {
        public Task<AvailableGroupManifestRead> GetAvailableAsync(string groupId, CancellationToken cancellationToken = default)
            => Task.FromResult(new AvailableGroupManifestRead
            {
                HighestAvailable = Parse(byVersion[byVersion.Keys.Max(StringComparer.Ordinal)!]),
            });

        public Task<GroupManifestRead> GetAtVersionAsync(
            string sourceKey, string groupId, string version, CancellationToken cancellationToken = default)
            => Task.FromResult(byVersion.TryGetValue(version, out var json)
                ? new GroupManifestRead(Parse(json), Refused: false)
                : GroupManifestRead.Absent);
    }

    private sealed class FakeGroups : IWorkloadGroupRepository
    {
        private readonly WorkloadGroup row = WorkloadGroup.Record(GroupId, SourceKey, FromVersion, Now);

        public Task<WorkloadGroup?> GetAsync(string groupId, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkloadGroup?>(row);

        public Task<bool> TryAddAsync(WorkloadGroup group, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task UpdateAsync(WorkloadGroup group, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeInstances : IWorkloadInstanceRepository
    {
        public List<WorkloadInstance> Rows { get; } = [];

        public void Add(Guid id, string workloadId)
            => Rows.Add(WorkloadInstance.Create(id, GroupInstance, GroupId, workloadId, Now));

        public Task<WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(Rows.FirstOrDefault(i => i.Id == id));

        public Task<WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId, CancellationToken cancellationToken = default)
            => Task.FromResult(Rows.FirstOrDefault(i => i.GroupInstanceId == pluginInstanceId && i.WorkloadId == workloadId));

        public Task<IReadOnlyList<WorkloadInstance>> ListByPluginInstanceAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(Rows.Where(i => i.GroupInstanceId == pluginInstanceId).ToList());

        public Task<IReadOnlyList<WorkloadInstance>> ListByStateAsync(WorkloadInstanceState state, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(Rows.Where(i => i.State == state).ToList());

        public Task<IReadOnlyList<WorkloadInstance>> ListAllAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkloadInstance>>(Rows.ToList());

        public Task<IReadOnlyDictionary<WorkloadInstanceState, int>> CountByStateAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<WorkloadInstanceState, int>>(new Dictionary<WorkloadInstanceState, int>());

        public Task AddAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<bool> TrySetRestoreBindingUnresolvedAsync(Guid workloadInstanceId, DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task DeleteAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static class Golden
    {
        public static void Check(string row, string actual)
        {
            actual.Should().NotBeEmpty(row);
            Table.Should().ContainKey(row);
            actual.ReplaceLineEndings("\n").TrimEnd('\n').Should().Be(Table[row].ReplaceLineEndings("\n"), row);
        }

        private static readonly Dictionary<string, string> Table = new(StringComparer.Ordinal)
        {
            ["runtime: docker, no workloadHost"] = """
                controller on docker hash=38969568293c30fa6ed1842010447736e953dae44b9cd814ccca8a30ac317397
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend:8080/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend:8080
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on docker hash=576ceeb72dee4df609917600d041e124e8b52babe32990232b930b0bf54c3245
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["runtime: docker, reads manual's url"] = """
                controller on docker hash=cdd09fb59cd13642acbf5e0c41c35e3eed4e82838d3c16def6ce99854be21655
                  REEVE_GATEWAY_URL Literal value=wss://GW.Example:443/base/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=wss://GW.Example:443/base/
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on docker hash=576ceeb72dee4df609917600d041e124e8b52babe32990232b930b0bf54c3245
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["runtime: kubernetes, namespace from the row"] = """
                controller on kubernetes hash=00e4a1e68dd3276316a97fd08ea78b35a8b0fc1f83bb49f6dd60dad51b8d8c19
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend.home.svc.cluster.local/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend.home.svc.cluster.local
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on kubernetes hash=ebf3b6bf4c95e17885812a70ff36a405a6822393d894c074945edb301e8c62b2
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["runtime: docker, url override"] = """
                controller on docker hash=374848d0bbd6d7a31089ecc82f7d616a940d2fbf11037712830618611b72311e
                  REEVE_GATEWAY_URL Literal value=ws://docker-override:1234/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://docker-override:1234
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on docker hash=576ceeb72dee4df609917600d041e124e8b52babe32990232b930b0bf54c3245
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["runtime: manual effective, no url"] = """
                controller on manual hash=f7054134613f9a38533415434fc6368a85fc0bf36d3beb934bb5bff0884a9e1e
                  REEVE_GATEWAY_URL Literal value=(null)
                  REEVE_BACKEND_URL Literal value=(null)
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on manual hash=087f6b7dfe14fe05675be43e2c7104062c57c23963eff7244c6d200d34cbc79e
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["runtime: manual effective"] = """
                controller on manual hash=6dae9dc0076d4bf2d2282fde920553b68caef0222ae0676a248fc5d9ca995c3a
                  REEVE_GATEWAY_URL Literal value=wss://GW.Example:443/base/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=wss://GW.Example:443/base/
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on manual hash=087f6b7dfe14fe05675be43e2c7104062c57c23963eff7244c6d200d34cbc79e
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["runtime: docker"] = """
                controller on docker hash=75f343c5d50720e8c80cbfec08fe2a68ab26270717a36d83ef99d63a9ca3cc25
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend:8080/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend:8080
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on docker hash=576ceeb72dee4df609917600d041e124e8b52babe32990232b930b0bf54c3245
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["runtime: kubernetes, no apiSchema"] = """
                controller on kubernetes hash=97d8f7f97a51c9ac1a97f1e2dc53d29ffc965216a8cb110f0c773298cc16f378
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend.reeve-backend.svc.cluster.local/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend.reeve-backend.svc.cluster.local
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on kubernetes hash=ebf3b6bf4c95e17885812a70ff36a405a6822393d894c074945edb301e8c62b2
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["runtime: docker, no workloadToken"] = """
                controller on docker hash=a4313870d5456bd6f2a92a50db526b2580cbe5301ff90d6f6e173a073c90301b
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend:8080/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend:8080
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on docker hash=576ceeb72dee4df609917600d041e124e8b52babe32990232b930b0bf54c3245
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["runtime: kubernetes"] = """
                controller on kubernetes hash=0722fdf9580db5e77d1e141f08b5167a5b3998c65b4108dfe4537d0193e2bd7b
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend.reeve-backend.svc.cluster.local/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend.reeve-backend.svc.cluster.local
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on kubernetes hash=ebf3b6bf4c95e17885812a70ff36a405a6822393d894c074945edb301e8c62b2
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["runtime: docker, heartbeat 45"] = """
                controller on docker hash=067faef343efec53860d5ddd862034d0343a8555c6c70f26cad41b2ca08fc244
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend:8080/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend:8080
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on docker hash=576ceeb72dee4df609917600d041e124e8b52babe32990232b930b0bf54c3245
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["runtime: docker, no apiSchema"] = """
                controller on docker hash=588694214150d0a8c46ec33da2724f7fb0b98e52c712beade105025072396439
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend:8080/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend:8080
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on docker hash=576ceeb72dee4df609917600d041e124e8b52babe32990232b930b0bf54c3245
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["planner: docker, in place"] = """
                target bridge on docker hash=5a488ba0b489b609388f715f54c98f249ff0d0bfd0a1960c244b77568165789e
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.1.0
                  material=
                previous bridge on docker hash=576ceeb72dee4df609917600d041e124e8b52babe32990232b930b0bf54c3245
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                target controller on docker hash=febdae60b638abce5548d6a37e94e0aace1fdfd0398c284cb44b6023744f72c5
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend:8080/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend:8080
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.1.0
                  material=
                previous controller on docker hash=588694214150d0a8c46ec33da2724f7fb0b98e52c712beade105025072396439
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend:8080/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend:8080
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["planner: docker, added workload"] = """
                target bridge on docker hash=175b60b61fd085eeefd53673567b09d358efe657256d41fc80eff184b173eee3
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7eafa921
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.1.0
                  material=
                target controller on docker hash=febdae60b638abce5548d6a37e94e0aace1fdfd0398c284cb44b6023744f72c5
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend:8080/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend:8080
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.1.0
                  material=
                previous controller on docker hash=38969568293c30fa6ed1842010447736e953dae44b9cd814ccca8a30ac317397
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend:8080/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend:8080
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["planner: kubernetes, in place"] = """
                target bridge on kubernetes hash=7e8818db7748f7d273f3900ba54e76af0c29f557a75416560c8cd0696bb70efd
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.1.0
                  material=
                previous bridge on kubernetes hash=ebf3b6bf4c95e17885812a70ff36a405a6822393d894c074945edb301e8c62b2
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                target controller on kubernetes hash=9cbfc57bc699e510866706704f06363742b2957b50e3516aa54c21f61b1279a8
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend.reeve-backend.svc.cluster.local/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend.reeve-backend.svc.cluster.local
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.1.0
                  material=
                previous controller on kubernetes hash=0722fdf9580db5e77d1e141f08b5167a5b3998c65b4108dfe4537d0193e2bd7b
                  REEVE_GATEWAY_URL Literal value=ws://reeve-backend.reeve-backend.svc.cluster.local/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=ws://reeve-backend.reeve-backend.svc.cluster.local
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["artifact: takeover"] = """
                compose bridge on manual hash=087f6b7dfe14fe05675be43e2c7104062c57c23963eff7244c6d200d34cbc79e
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                compose controller on manual hash=e25fc8a41e0679bf5af6de771526ce30685fedf2da7980ea13ce82e0e92ecccc
                  REEVE_GATEWAY_URL Literal value=wss://gw.example/base/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=wss://gw.example/base/
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                kubernetes bridge on manual hash=087f6b7dfe14fe05675be43e2c7104062c57c23963eff7244c6d200d34cbc79e
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                kubernetes controller on manual hash=e25fc8a41e0679bf5af6de771526ce30685fedf2da7980ea13ce82e0e92ecccc
                  REEVE_GATEWAY_URL Literal value=wss://gw.example/base/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=wss://gw.example/base/
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["preview"] = """
                controller on docker hash=(synthetic)
                  REEVE_GATEWAY_URL Literal value=wss://gateway.invalid/hubs/workloads/ws/workloads/{instanceId}
                  REEVE_BACKEND_URL Literal value=wss://gateway.invalid/hubs/workloads
                  REEVE_INSTANCE_ID Literal value={instanceId}
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=(null)
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                bridge on docker hash=(synthetic)
                  BRIDGE_TOKEN SecretRef ref=(null)
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["artifact: reveal True"] = """
                compose bridge on manual hash=087f6b7dfe14fe05675be43e2c7104062c57c23963eff7244c6d200d34cbc79e
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                compose controller on manual hash=e25fc8a41e0679bf5af6de771526ce30685fedf2da7980ea13ce82e0e92ecccc
                  REEVE_GATEWAY_URL Literal value=wss://gw.example/base/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=wss://gw.example/base/
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
            ["artifact: reveal False"] = """
                compose bridge on manual hash=087f6b7dfe14fe05675be43e2c7104062c57c23963eff7244c6d200d34cbc79e
                  BRIDGE_TOKEN SecretRef ref=reeve-wl-acme-zwave-bridge-7c3d2e19
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                compose controller on manual hash=e25fc8a41e0679bf5af6de771526ce30685fedf2da7980ea13ce82e0e92ecccc
                  REEVE_GATEWAY_URL Literal value=wss://gw.example/base/ws/workloads/0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_BACKEND_URL Literal value=wss://gw.example/base/
                  REEVE_INSTANCE_ID Literal value=0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44
                  REEVE_SPEC_HASH SpecHash (the spec hash)
                  REEVE_WORKLOAD_TOKEN SecretRef ref=reeve-wl-acme-zwave-controller-0f8e1a52
                  BRIDGE_HOST Literal value=(null)
                  REEVE_API_SCHEMA Literal value=3
                  REEVE_APP_VERSION Literal value=1.0.0
                  material=
                """,
        };
    }
}
