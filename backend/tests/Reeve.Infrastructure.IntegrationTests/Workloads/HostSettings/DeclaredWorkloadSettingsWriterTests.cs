using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using static Reeve.Infrastructure.IntegrationTests.Workloads.HostSettings.HostSettingsHarness;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.HostSettings;

[Collection("InfrastructureIntegration")]
public sealed class DeclaredWorkloadSettingsWriterTests
{
    private static readonly ManagedWorkloadSettings Both = new(ProvidersManaged: true, OrchestratorManaged: true);

    private static readonly ManagedWorkloadSettings ProvidersOnly = new(ProvidersManaged: true, OrchestratorManaged: false);

    private static readonly ManagedWorkloadSettings Nothing = new(ProvidersManaged: false, OrchestratorManaged: false);

    private static readonly (string Key, string? Value)[] DockerSelected =
    [
        ("Managed:WorkloadProviders:Docker:SocketUri", "unix:///var/run/docker.sock"),
        ("Managed:WorkloadProviders:Docker:RegistryCredentials:0:HostPattern", "registry.test"),
        ("Managed:WorkloadProviders:Docker:RegistryCredentials:0:Username", "deploy"),
        ("Managed:WorkloadProviders:Docker:RegistryCredentials:0:Token", DockerToken),
        ("Managed:WorkloadOrchestrator:Provider", "docker"),
    ];

    private static readonly (string Key, string? Value)[] ManualOnly = [("Managed:WorkloadProviders:Manual:ExternalGatewayUrl", "wss://reeve.example.test")];

    private static IConfigurationRoot Declaration(params (string Key, string? Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(pair => pair.Key, pair => pair.Value)).Build();

    private static WorkloadInstance InstanceOn(WorkloadProviderId provider)
    {
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", "controller", DateTimeOffset.UtcNow);
        instance.SetProvider(provider, DateTimeOffset.UtcNow);
        return instance;
    }

    private static HostSettingsHarness Harness(ReeveDbContext db, IManagedWorkloadSettings managed, params WorkloadInstance[] instances)
    {
        var harness = new HostSettingsHarness(db, TestDbContextFactory.DataProtectionProvider, managed);
        harness.UseRealJudge(instances);
        return harness;
    }

    private static async Task<IReadOnlyDictionary<string, PendingDeclaration>> PendingAsync(ReeveDbContext db)
    {
        db.ChangeTracker.Clear();
        return await PendingDeclarations.ReadAsync(new EfOpenAlertReader(ScopeFactoryForTests.Handing(db)), CancellationToken.None);
    }

    private static WorkloadSettingsFeatureConfig<WorkloadOrchestratorConfig> FeatureConfig(HostSettingsHarness harness, bool managed) =>
        new(FeatureKeys.WorkloadOrchestrator, harness.Settings, managed, WorkloadSettingsFeatureConfig<WorkloadOrchestratorConfig>.Orchestrator);

    [Fact]
    public async Task A_declaration_with_a_gateway_url_that_memory_already_holds_sends_nothing_to_the_database()
    {
        var name = $"declared_idle_{Guid.NewGuid():N}";
        var declaration = Declaration([.. ManualOnly, ("Managed:WorkloadOrchestrator:Provider", "manual")]);
        await using var seed = await TestDbContextFactory.CreateAsync(name);
        await Harness(seed, Both).DeclaredWriter(declaration).ApplyAsync(CancellationToken.None);
        (await PendingAsync(seed)).Should().BeEmpty();
        var commands = new CommandCounter();
        await using var db = TestDbContextFactory.Create(name, ensureFresh: false, interceptors: [commands]);
        var harness = Harness(db, Both);
        await harness.Settings.ReloadAsync(CancellationToken.None);
        var writer = harness.DeclaredWriter(
            declaration, harness.Settings, new FakeConfigView<OpenAlertState>(AlertStates.Open([])));
        var loaded = commands.Total;

        await writer.ApplyAsync(CancellationToken.None);

        harness.Settings.Current.Gateway.ManualExternalGatewayUrl.Should().Be("wss://reeve.example.test");
        commands.Total.Should().Be(loaded);
    }

    [Fact]
    public async Task A_declaration_appears_in_the_ordinary_rows_with_its_secrets_encrypted_and_every_replica_serves_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync("declared_workloads_written");
        var harness = Harness(db, Both);

        await harness.DeclaredWriter(Declaration(DockerSelected)).ApplyAsync(CancellationToken.None);

        (await harness.HostRowsTextAsync()).Should().NotContain(DockerToken).And.Contain("registry.test");
        await using var otherContext = await TestDbContextFactory.CreateAsync("declared_workloads_written", ensureFresh: false);
        var other = Harness(otherContext, Both);
        await other.Settings.ReloadAsync(CancellationToken.None);
        var served = other.Settings.Current.Library;
        served.Provider.Should().Be(DockerProvider.Id);
        served.ConfiguredProviders.Should().Equal(DockerProvider.Id);
        JsonSerializer.Serialize(served.Providers).Should().Contain(DockerToken);
        await harness.Consent.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
        (await PendingAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_same_declaration_applied_twice_writes_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync("declared_workloads_twice");
        var harness = Harness(db, Both);
        var writer = harness.DeclaredWriter(Declaration(DockerSelected));
        await writer.ApplyAsync(CancellationToken.None);
        var providers = await harness.HostRowStateAsync("providers");
        var selection = await harness.HostRowStateAsync("selection");
        harness.Clock.UtcNow = harness.Clock.UtcNow.AddMinutes(1);

        await writer.ApplyAsync(CancellationToken.None);

        (await harness.HostRowStateAsync("providers")).Should().Be(providers);
        (await harness.HostRowStateAsync("selection")).Should().Be(selection);
        await harness.Consent.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stored_secret_equal_to_the_declared_one_is_not_a_change_and_a_different_one_is()
    {
        await using var db = await TestDbContextFactory.CreateAsync("declared_workloads_secret");
        var harness = Harness(db, Both);
        await harness.DeclaredWriter(Declaration(DockerSelected)).ApplyAsync(CancellationToken.None);
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlRawAsync("UPDATE integration.workload_settings SET updated_utc = '2026-01-01T00:00:00Z'"));
        var stored = await harness.HostRowStateAsync("providers");

        await harness.DeclaredWriter(Declaration(DockerSelected)).ApplyAsync(CancellationToken.None);
        var afterEqual = await harness.HostRowStateAsync("providers");
        await harness.DeclaredWriter(Declaration(
            [.. DockerSelected.Where(pair => !pair.Key.EndsWith(":Token", StringComparison.Ordinal)), ("Managed:WorkloadProviders:Docker:RegistryCredentials:0:Token", "rotated")]))
            .ApplyAsync(CancellationToken.None);

        afterEqual.Should().Be(stored);
        (await harness.HostRowStateAsync("providers")).Should().NotBe(stored);
        JsonSerializer.Serialize((await harness.Store.LoadAsync())!.Providers).Should().Contain("rotated").And.NotContain(DockerToken);
    }

    [Fact]
    public async Task A_declaration_that_drops_a_provider_in_use_leaves_the_rows_and_raises_an_alert_and_applies_once_the_workload_is_gone()
    {
        await using var db = await TestDbContextFactory.CreateAsync("declared_workloads_in_use");
        var harness = Harness(db, ProvidersOnly, InstanceOn(DockerProvider.Id));
        await harness.Store.SaveAsync(Installation(provider: "manual"));
        await harness.Settings.ReloadAsync(CancellationToken.None);
        var rows = await harness.HostRowsTextAsync();
        var writer = harness.DeclaredWriter(Declaration(ManualOnly));

        await writer.ApplyAsync(CancellationToken.None);
        await writer.ApplyAsync(CancellationToken.None);

        (await harness.HostRowsTextAsync()).Should().Be(rows);
        var pending = (await PendingAsync(db)).Should().ContainSingle().Which.Value;
        pending.Code.Should().Be(WorkloadSettingsBlockCodes.ProviderInUse);
        pending.Reason.Should().Contain("acme.zwave/controller");
        await harness.Consent.DidNotReceive().EnforceAllAsync(Arg.Any<CancellationToken>());

        harness.Instances = [];
        await writer.ApplyAsync(CancellationToken.None);

        (await harness.Store.LoadAsync())!.ConfiguredProviders.Should().Equal(ManualProvider.Id);
        (await PendingAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_secret_reference_that_does_not_resolve_leaves_the_rows_and_raises_an_alert_naming_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync("declared_workloads_reference");
        var harness = Harness(db, Both);
        await harness.Store.SaveAsync(Installation());
        await harness.Settings.ReloadAsync(CancellationToken.None);
        var providers = await harness.HostRowStateAsync("providers");

        await harness.DeclaredWriter(Declaration(
            ("Managed:WorkloadProviders:Kubernetes:Kubeconfig_REF", "vault:cluster#kubeconfig"),
            ("Managed:WorkloadOrchestrator:Provider", "kubernetes"))).ApplyAsync(CancellationToken.None);

        (await harness.HostRowStateAsync("providers")).Should().Be(providers);
        var pending = (await PendingAsync(db)).Should().ContainSingle().Which;
        pending.Key.Should().Be(FeatureKeys.WorkloadProviders);
        pending.Value.Code.Should().Be(DeclarationRefusal.InvalidCode);
        pending.Value.Reason.Should().Be("Cannot resolve Kubernetes:Kubeconfig (vault:cluster#kubeconfig)");
        (await harness.Store.LoadAsync())!.Mirrors.Should().BeEmpty("the other declared part is written on its own");
    }

    [Fact]
    public async Task A_selection_that_waits_for_the_declared_list_applies_in_the_same_pass()
    {
        await using var db = await TestDbContextFactory.CreateAsync("declared_workloads_order");
        var harness = Harness(db, Both);
        await harness.DeclaredWriter(Declaration([.. ManualOnly, ("Managed:WorkloadOrchestrator:Provider", "manual")])).ApplyAsync(CancellationToken.None);

        await harness.DeclaredWriter(Declaration([.. ManualOnly, .. DockerSelected])).ApplyAsync(CancellationToken.None);

        var stored = (await harness.Store.LoadAsync())!;
        stored.Provider.Should().Be(DockerProvider.Id);
        stored.ConfiguredProviders.Should().BeEquivalentTo([DockerProvider.Id, ManualProvider.Id]);
        (await PendingAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task Consent_that_could_not_be_enforced_after_a_write_is_enforced_on_the_next_pass()
    {
        await using var db = await TestDbContextFactory.CreateAsync("declared_workloads_consent");
        var harness = Harness(db, Both);
        harness.Consent.EnforceAllAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("unreachable"));
        var writer = harness.DeclaredWriter(Declaration(DockerSelected));
        var first = async () => await writer.ApplyAsync(CancellationToken.None);
        await first.Should().ThrowAsync<InvalidOperationException>();
        harness.Consent.ClearReceivedCalls();
        harness.Consent.EnforceAllAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        await writer.ApplyAsync(CancellationToken.None);
        await writer.ApplyAsync(CancellationToken.None);

        await harness.Consent.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_panel_is_refused_while_a_part_is_declared_and_edits_the_same_rows_once_the_declaration_is_gone()
    {
        await using var db = await TestDbContextFactory.CreateAsync("declared_workloads_handed_back");
        var declared = Harness(db, Both);
        await declared.DeclaredWriter(Declaration(DockerSelected)).ApplyAsync(CancellationToken.None);
        var edit = (await declared.Store.LoadAsync())! with { ConfiguredProviders = null, Provider = KubernetesProvider.Id };

        var refused = FeatureConfig(declared, managed: true).EnsureWritable;
        refused.Should().Throw<FeatureManagedException>();
        var rows = await declared.HostRowsTextAsync();
        await declared.OrchestratorWriter().UpdateAsync(edit, CancellationToken.None);
        (await declared.HostRowsTextAsync()).Should().Be(rows, "a write that reaches the store leaves the declared parts out");

        var handedBack = Harness(db, Nothing);
        await handedBack.Settings.ReloadAsync(CancellationToken.None);
        var stored = (await handedBack.Store.LoadAsync())!;
        JsonSerializer.Serialize(stored.Providers).Should().Contain(DockerToken);
        stored.ConfiguredProviders.Should().BeNull();

        await handedBack.DeclaredWriter(Declaration()).ApplyAsync(CancellationToken.None);
        FeatureConfig(handedBack, managed: false).EnsureWritable();
        await handedBack.OrchestratorWriter().UpdateAsync(edit, CancellationToken.None);

        (await handedBack.Store.LoadAsync())!.Provider.Should().Be(KubernetesProvider.Id);
        (await PendingAsync(db)).Should().BeEmpty();
    }
}
