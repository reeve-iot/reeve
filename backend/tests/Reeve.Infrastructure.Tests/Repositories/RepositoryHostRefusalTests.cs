using AwesomeAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Application.Repositories;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Reeve.Infrastructure.Widgets;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class RepositoryHostRefusalTests
{
    private const string SelfHosted = "gitlab.example.org";

    private static RepositoryHostPolicy HostPolicy() =>
        new(Options.Create(new RepositoryHostPolicyOptions()));

    private static SsrfGuard Egress(params string[] hosts) =>
        TestEgressAllowlistProvider.GuardWith(new TestAllowlist { AllowedHosts = [.. hosts] });

    private static BlueprintRepositoryUrlAdmission Blueprints(params string[] egressHosts) =>
        new(HostPolicy(), Egress(egressHosts), Substitute.For<IBlockedEgressRecorder>());

    private static WidgetRepositoryService Widgets(params string[] egressHosts) => new(
        db: null!, auditWriter: null!, clock: null!, httpClientFactory: null!, objectStorageProvider: null!,
        hostPolicy: HostPolicy(), credentialStore: null!, ociClient: null!, ssrfGuard: Egress(egressHosts),
        blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
        indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(), capabilities: DeploymentCapabilities.All, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), host: Reeve.Application.Versioning.HostRuntimeVersion.Current);

    private static ResourceIndexService Indexes(params string[] egressHosts) => new(
        db: null!, hostPolicy: HostPolicy(), repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), materialization: null!, auditWriter: null!,
        ssrfGuard: Egress(egressHosts), blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(), clock: null!,
        indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(), managedRows: null!);

    private static AddBlueprintRepositoryRequest Blueprint(string url, string? template = null) =>
        new("bp", url, "main", "Community", RawUrlTemplate: template);

    [Fact]
    public void A_blueprint_host_the_egress_allowlist_refuses_is_named_with_the_allowlist()
    {
        var act = () => Blueprints("gitlab.com").EnsureAdmissible(Blueprint("https://github.com/acme/blueprints"), Guid.NewGuid());

        var message = act.Should().Throw<InvalidBlueprintRepositoryUrlException>().Which.Message;
        message.Should().Contain("'github.com'").And.Contain("egress allowlist").And.NotContain("Use github.com");
    }

    [Fact]
    public void A_refused_port_is_named_with_the_host()
    {
        var act = () => Blueprints("github.com:443").EnsureAdmissible(Blueprint("https://github.com:8443/acme/blueprints"), Guid.NewGuid());

        act.Should().Throw<InvalidBlueprintRepositoryUrlException>().Which.Message.Should().Contain("'github.com:8443'");
    }

    [Fact]
    public void A_refusal_for_another_reason_than_the_allowlist_keeps_that_reason()
    {
        var act = () => Blueprints("github.com").EnsureAdmissible(Blueprint("ftp://github.com/acme/blueprints"), Guid.NewGuid());

        act.Should().Throw<InvalidBlueprintRepositoryUrlException>().Which.Message
            .Should().Contain("scheme 'ftp'").And.NotContain("egress allowlist");
    }

    [Fact]
    public void A_blueprint_host_the_egress_allowlist_lets_through_but_reeve_does_not_read_from_names_the_repository_hosts()
    {
        var act = () => Blueprints(SelfHosted).EnsureAdmissible(Blueprint($"https://{SelfHosted}/acme/blueprints"), Guid.NewGuid());

        var message = act.Should().Throw<InvalidBlueprintRepositoryUrlException>().Which.Message;
        message.Should().Contain($"'{SelfHosted}'").And.Contain("Repositories:AllowedHosts").And.NotContain("Use github.com");
    }

    [Fact]
    public void A_blueprint_template_on_a_host_reeve_does_not_read_from_names_the_template_host()
    {
        var template = $"https://{SelfHosted}/raw/{{branch}}/{{path}}";

        var act = () => Blueprints(SelfHosted, "github.com").EnsureAdmissible(
            Blueprint("https://github.com/acme/blueprints", template), Guid.NewGuid());

        act.Should().Throw<InvalidBlueprintRepositoryUrlException>().Which.Message
            .Should().Contain($"'{SelfHosted}'").And.Contain("Repositories:AllowedHosts");
    }

    [Fact]
    public void An_admitted_blueprint_host_raises_no_refusal()
    {
        var act = () => Blueprints("github.com").EnsureAdmissible(Blueprint("https://github.com/acme/blueprints"), Guid.NewGuid());

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("Release", "https://gitlab.example.org/acme/widgets")]
    [InlineData("Oci", "gitlab.example.org/acme/widgets")]
    public async Task A_widget_host_reeve_does_not_read_from_names_the_repository_hosts(string provider, string url)
    {
        var act = () => Widgets(SelfHosted).AddRepositoryAsync(
            Guid.NewGuid(), new AddWidgetRepositoryRequest("w", url, "main", "Community", Provider: provider));

        var message = (await act.Should().ThrowAsync<InvalidWidgetRepositoryUrlException>()).Which.Message;
        message.Should().Contain($"'{SelfHosted}'").And.Contain("Repositories:AllowedHosts").And.NotContain("RawUrlTemplate");
    }

    [Fact]
    public async Task A_widget_host_the_egress_allowlist_refuses_is_named_with_the_allowlist()
    {
        var act = () => Widgets("gitlab.com").AddRepositoryAsync(
            Guid.NewGuid(), new AddWidgetRepositoryRequest("w", "https://github.com/acme/widgets", "main", "Community", Provider: "Release"));

        (await act.Should().ThrowAsync<InvalidWidgetRepositoryUrlException>()).Which.Message
            .Should().Contain("'github.com'").And.Contain("egress allowlist");
    }

    [Fact]
    public async Task A_resource_index_host_reeve_does_not_read_from_names_the_repository_hosts()
    {
        var act = () => Indexes(SelfHosted).AddIndexAsync(
            Guid.NewGuid(), new AddResourceIndexRequest("idx", $"https://{SelfHosted}/index.json", "main", 0, null), CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidResourceIndexUrlException>()).Which.Message
            .Should().Contain($"'{SelfHosted}'").And.Contain("Repositories:AllowedHosts");
    }

    [Fact]
    public async Task A_resource_index_host_the_egress_allowlist_refuses_is_named_with_the_allowlist()
    {
        var act = () => Indexes("gitlab.com").AddIndexAsync(
            Guid.NewGuid(), new AddResourceIndexRequest("idx", "https://github.com/acme/index.json", "main", 0, null), CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidResourceIndexUrlException>()).Which.Message
            .Should().Contain("'github.com'").And.Contain("egress allowlist");
    }
}
