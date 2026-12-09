using System.Text;
using System.Text.Json;
using Reeve.Contracts.Workloads;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Reeve.Infrastructure.Observability;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Managed;

public sealed class ManagedWorkloadUnmanageTests
{
    private readonly FakeTimeProvider time = new();
    private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();
    private readonly AppliedSnapshotResolver resolver = new();
    private readonly IWorkloadRowsSeedSession session = Substitute.For<IWorkloadRowsSeedSession>();
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options);
    private readonly List<(WorkloadOrchestratorSettings Document, WorkloadSettingsParts Parts)> saved = [];
    private readonly RecordingLogger<ManagedWorkloadRowsSeeder> logger = new();
    private WorkloadOrchestratorSettings stored = new();

    public ManagedWorkloadUnmanageTests()
    {
        session.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => stored);
        session.SaveAsync(Arg.Any<WorkloadOrchestratorSettings>(), Arg.Any<WorkloadSettingsParts>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                saved.Add((call.Arg<WorkloadOrchestratorSettings>(), call.Arg<WorkloadSettingsParts>()));
                return Task.CompletedTask;
            });
    }

    private ManagedWorkloadRowsSeeder Seeder()
    {
        var sessions = Substitute.For<IWorkloadRowsSeedSessions>();
        sessions.Open(db).Returns(session);
        return new ManagedWorkloadRowsSeeder(sessions, logger);
    }

    private static IConfiguration Json(string json) =>
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();

    private async Task SeedProvidersFromAsync(string section)
    {
        var configuration = Json($$"""{ "Managed": { "WorkloadProviders": {{section}} } }""");
        var descriptor = new WorkloadProvidersDescriptor(configuration);
        var codec = new AppliedSnapshotCodec<DeclaredWorkloadProviders>(descriptor, c => c.Get<DeclaredWorkloadProviders>());
        var declared = codec.Declare(configuration.GetSection("Managed:WorkloadProviders"), "Managed:WorkloadProviders");
        declared.Problems.Should().BeEmpty();
        var document = codec.StoredDocument(declared, protection.CreateProtector(descriptor.DataProtectionPurpose));
        var seeder = Seeder();
        var target = new AppliedSnapshotUnmanageTarget<DeclaredWorkloadProviders>(
            descriptor, codec, protection, resolver, new KnownSecretRegistry(8, null, 20_000, time), new AppliedSnapshotBudget(TimeSpan.FromSeconds(5)), time,
            seeder.SeedProvidersAsync);

        await target.SeedAsync(document, db, CancellationToken.None);
    }

    [Fact]
    public async Task Un_managing_the_list_writes_only_the_providers_part_with_an_inline_secret_carried()
    {
        stored = new WorkloadOrchestratorSettings { Provider = KubernetesProvider.Id, AllowUnpinnedImages = true };

        await SeedProvidersFromAsync(
            """{ "Docker": { "SocketUri": "unix:///declared.sock", "RegistryCredentials": [ { "HostPattern": "r.test", "Username": "u", "Token": "inline-secret" } ] } }""");

        var (document, parts) = saved.Should().ContainSingle().Subject;
        parts.Should().Be(WorkloadSettingsParts.Providers);
        document.Entry(DockerProvider.Id).GetProperty("registryCredentials")[0].GetProperty("token").GetString().Should().Be("inline-secret");
        document.Entry(DockerProvider.Id).GetProperty("socketUri").GetString().Should().Be("unix:///declared.sock");
        document.Provider.Should().Be(KubernetesProvider.Id);
        document.AllowUnpinnedImages.Should().BeTrue();
        await session.Received().AnnounceAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_secret_reference_that_still_resolves_is_carried_as_its_value()
    {
        resolver.Values["vault://kubeconfig"] = "resolved-kubeconfig";

        await SeedProvidersFromAsync("""{ "Kubernetes": { "ConnectionMode": "remoteKubeconfig", "Kubeconfig_REF": "vault://kubeconfig" } }""");

        saved.Single().Document.Entry(KubernetesProvider.Id).GetProperty("kubeconfig").GetString().Should().Be("resolved-kubeconfig");
    }

    private const string UnresolvedDeclaration =
        """
        {
          "Kubernetes": { "Namespace": "reeve", "ConnectionMode": "remoteKubeconfig", "KubeconfigContext": "prod", "Kubeconfig_REF": "vault://missing" },
          "Docker": { "SocketUri": "unix:///declared.sock", "RegistryCredentials": [ { "HostPattern": "r.test", "Username": "u", "AuthType": "Bearer", "Token_REF": "vault://missing-token" } ] }
        }
        """;

    [Fact]
    public async Task A_secret_reference_that_does_not_resolve_leaves_only_that_secret_not_set_and_carries_the_entry_and_its_placement()
    {
        await SeedProvidersFromAsync(UnresolvedDeclaration);

        var document = saved.Single().Document;
        var kubernetes = document.Entry(KubernetesProvider.Id);
        kubernetes.GetProperty("namespace").GetString().Should().Be("reeve");
        kubernetes.GetProperty("connectionMode").GetString().Should().Be("remoteKubeconfig");
        kubernetes.GetProperty("kubeconfigContext").GetString().Should().Be("prod");
        kubernetes.TryGetProperty("kubeconfig", out _).Should().BeFalse();
        var docker = document.Entry(DockerProvider.Id);
        docker.GetProperty("socketUri").GetString().Should().Be("unix:///declared.sock");
        var credential = docker.GetProperty("registryCredentials").EnumerateArray().Should().ContainSingle().Subject;
        credential.GetProperty("hostPattern").GetString().Should().Be("r.test");
        credential.GetProperty("username").GetString().Should().Be("u");
        credential.GetProperty("authType").GetString().Should().Be("bearer");
        credential.GetProperty("token").GetString().Should().BeEmpty();
    }

    [Fact]
    public async Task The_fields_that_came_back_not_set_are_logged_without_values()
    {
        await SeedProvidersFromAsync(UnresolvedDeclaration);

        var messages = logger.Entries.Select(entry => entry.Message).ToList();
        messages.Should().Contain(message => message.Contains("kubernetes") && message.Contains("kubeconfig"));
        messages.Should().Contain(message => message.Contains("docker") && message.Contains("r.test"));
        messages.Should().NotContain(message => message.Contains("vault://"));
    }

    [Fact]
    public async Task After_an_un_manage_with_a_bound_instance_the_kubeconfig_can_be_entered_again_and_an_unrelated_write_is_accepted_meanwhile()
    {
        await SeedProvidersFromAsync(UnresolvedDeclaration);
        var rows = saved.Single().Document;
        var rules = Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit.Rules();
        var instances = new[] { Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit.InstanceOn(KubernetesProvider.Id) };

        var unrelated = WorkloadSettingsChange.ReplaceSelection(rules, rows, new WorkloadOrchestratorConfig { Provider = KubernetesProvider.Id, Mirrors = [] });
        var reentered = WorkloadSettingsChange.ReplaceProviderEntry(
            rules, rows, KubernetesProvider.Id,
            JsonElement.Parse(new System.Text.Json.Nodes.JsonObject
            {
                ["namespace"] = "reeve", ["connectionMode"] = "remoteKubeconfig", ["kubeconfigContext"] = "prod",
                ["kubeconfig"] = """{"apiVersion":"v1","kind":"Config","clusters":[{"name":"c","cluster":{"server":"https://k8s.test:6443","certificate-authority-data":"Y2VydA=="}}],"contexts":[{"name":"prod","context":{"cluster":"c","user":"u"}}],"current-context":"prod","users":[{"name":"u","user":{"token":"t"}}]}""",
            }.ToJsonString()));

        unrelated.Provider.Should().Be(KubernetesProvider.Id);
        var verdict = await Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit.Judge(rows, instances)
            .JudgeAsync(reentered, WorkloadHostFactsFactory.For(false), CancellationToken.None);
        verdict.Blocks.Should().NotContain(block => block.Code == WorkloadSettingsBlockCodes.ProviderInUse);
    }

    [Fact]
    public async Task Un_managing_the_selection_writes_only_the_selection_part_and_keeps_the_providers_of_the_rows()
    {
        stored = new WorkloadOrchestratorSettings().WithProvider(KubernetesProvider.Id, new { defaultStorageClassName = "fast" });
        var configuration = Json("""{ "Managed": { "WorkloadOrchestrator": { "Provider": "manual", "AllowUnpinnedImages": true } } }""");
        var descriptor = new WorkloadOrchestratorDescriptor();
        var codec = new AppliedSnapshotCodec<DeclaredWorkloadOrchestrator>(descriptor, c => c.Get<DeclaredWorkloadOrchestrator>());
        var declared = codec.Declare(configuration.GetSection("Managed:WorkloadOrchestrator"), "Managed:WorkloadOrchestrator");
        var target = new AppliedSnapshotUnmanageTarget<DeclaredWorkloadOrchestrator>(
            descriptor, codec, protection, resolver, new KnownSecretRegistry(8, null, 20_000, time), new AppliedSnapshotBudget(TimeSpan.FromSeconds(5)), time,
            Seeder().SeedSelectionAsync);

        await target.SeedAsync(codec.StoredDocument(declared, protection.CreateProtector(descriptor.DataProtectionPurpose)), db, CancellationToken.None);

        var (document, parts) = saved.Should().ContainSingle().Subject;
        parts.Should().Be(WorkloadSettingsParts.Selection);
        document.Provider.Should().Be(ManualProvider.Id);
        document.AllowUnpinnedImages.Should().BeTrue();
        document.Providers.Keys.Should().BeEquivalentTo([KubernetesProvider.Id]);
    }
}
