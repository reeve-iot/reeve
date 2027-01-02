using AwesomeAssertions;
using Reeve.Infrastructure.Configuration.Managed;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Blueprints;
using Reeve.Application.Repositories;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Widgets;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class EgressBoundaryAttributionServiceTests
{
    private sealed class FakeRecorder : IBlockedEgressRecorder
    {
        public readonly List<BlockedEgressSignal> Signals = new();
        public void Record(BlockedEgressSignal signal) => Signals.Add(signal);
    }

    private static SsrfGuard GuardRejectingHost() =>
        TestEgressAllowlistProvider.GuardWith(new TestAllowlist { AllowedHosts = ["allowed.example.com"] });

    [Fact]
    public async Task Blueprint_add_boundary_block_records_signal_with_core_blueprints_and_preserves_wrap()
    {
        var recorder = new FakeRecorder();
        var actor = Guid.NewGuid();
        var service = new BlueprintRepositoryService(
            db: null!, workflowDb: null!, settlements: null!, workflowTransaction: null!, workflowService: null!,
            draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: null!,
            clock: null!, httpClientFactory: null!,
            bindingValidator: null!, options: null!, objectStorageProvider: null!, authorizationService: null!,
            hostPolicy: null!, credentialStore: null!, ssrfGuard: GuardRejectingHost(), blockedEgressRecorder: recorder,
            scopeFactory: null!, indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(), capabilities: DeploymentCapabilities.All, blockRegistry: null!, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance,
            expressionNames: null!);

        var act = () => service.AddRepositoryAsync(
            actor,
            new AddBlueprintRepositoryRequest("bp", "https://evil.example.com/repo", "main", "Community", RawUrlTemplate: null),
            cancellationToken: CancellationToken.None);

        await act.Should().ThrowAsync<InvalidBlueprintRepositoryUrlException>();

        var signal = recorder.Signals.Should().ContainSingle().Subject;
        signal.Subsystem.Should().Be("core:blueprints");
        signal.Reason.Should().Be("HostNotAllowlisted");
        signal.Host.Should().Be("evil.example.com");
        signal.ActorUserId.Should().Be(actor);
    }

    [Fact]
    public async Task Blueprint_add_with_a_template_on_a_blocked_host_records_the_template_host_and_names_the_template()
    {
        var recorder = new FakeRecorder();
        var actor = Guid.NewGuid();
        var service = new BlueprintRepositoryService(
            db: null!, workflowDb: null!, settlements: null!, workflowTransaction: null!, workflowService: null!,
            draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: null!,
            clock: null!, httpClientFactory: null!,
            bindingValidator: null!, options: null!, objectStorageProvider: null!, authorizationService: null!,
            hostPolicy: null!, credentialStore: null!, ssrfGuard: GuardRejectingHost(), blockedEgressRecorder: recorder,
            scopeFactory: null!, indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(), capabilities: DeploymentCapabilities.All, blockRegistry: null!, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance,
            expressionNames: null!);
        const string template = "https://evil.example.com/raw/{branch}/{path}";

        var act = () => service.AddRepositoryAsync(
            actor,
            new AddBlueprintRepositoryRequest("bp", "https://allowed.example.com/repo", "main", "Community", RawUrlTemplate: template),
            cancellationToken: CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidBlueprintRepositoryUrlException>())
            .Which.Message.Should().StartWith($"The URL '{template}' is not allowed.");
        var signal = recorder.Signals.Should().ContainSingle().Subject;
        signal.Subsystem.Should().Be("core:blueprints");
        signal.Host.Should().Be("evil.example.com");
        signal.Scheme.Should().Be("https");
        signal.ActorUserId.Should().Be(actor);
    }

    [Fact]
    public async Task Widget_add_boundary_block_records_signal_with_core_widgets_and_preserves_wrap()
    {
        var recorder = new FakeRecorder();
        var actor = Guid.NewGuid();
        var service = new WidgetRepositoryService(
            db: null!, auditWriter: null!, clock: null!, httpClientFactory: null!, objectStorageProvider: null!,
            hostPolicy: null!, credentialStore: null!, ociClient: null!, ssrfGuard: GuardRejectingHost(),
            blockedEgressRecorder: recorder, indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(), capabilities: DeploymentCapabilities.All, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), host: Reeve.Application.Versioning.HostRuntimeVersion.Current);

        var act = () => service.AddRepositoryAsync(
            actor,
            new AddWidgetRepositoryRequest("w", "https://evil.example.com/repo", "main", "Community", Provider: "Release"),
            cancellationToken: CancellationToken.None);

        await act.Should().ThrowAsync<InvalidWidgetRepositoryUrlException>();

        var signal = recorder.Signals.Should().ContainSingle().Subject;
        signal.Subsystem.Should().Be("core:widgets");
        signal.Reason.Should().Be("HostNotAllowlisted");
        signal.Host.Should().Be("evil.example.com");
        signal.ActorUserId.Should().Be(actor);
    }

    [Fact]
    public async Task ResourceIndex_add_boundary_block_records_signal_with_core_resource_index_and_preserves_wrap()
    {
        var recorder = new FakeRecorder();
        var service = new ResourceIndexService(
            db: null!, hostPolicy: null!, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), materialization: null!, auditWriter: null!,
            ssrfGuard: GuardRejectingHost(), blockedEgressRecorder: recorder, clock: null!, indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            managedRows: null!);

        var act = () => service.AddIndexAsync(
            Guid.NewGuid(),
            new AddResourceIndexRequest("idx", "https://evil.example.com/index.json", "main", 0, null),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidResourceIndexUrlException>();

        var signal = recorder.Signals.Should().ContainSingle().Subject;
        signal.Subsystem.Should().Be("core:resource-index");
        signal.Reason.Should().Be("HostNotAllowlisted");
        signal.Host.Should().Be("evil.example.com");
    }
}
