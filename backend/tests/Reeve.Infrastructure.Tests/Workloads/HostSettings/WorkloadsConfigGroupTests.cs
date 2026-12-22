using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.HostSettings;

public sealed class WorkloadsConfigGroupTests
{
    private readonly WorkloadSecretProtection protection = new(Keys(), Rules());

    [Fact]
    public void The_library_is_served_the_document_without_the_gateway_urls_and_the_host_reads_them_apart()
    {
        var snapshot = Build(Stored(GatewayUrlsInDocument.With(
            Installation(), new GatewaySettingsRow("ws://docker", "ws://kubernetes", null, "ws://manual"))));

        GatewayUrlsInDocument.Read(snapshot.Library).Should().Be(new GatewaySettingsRow(null, null, "reeve", null));
        Entry(snapshot.Library, DockerProvider.Id)["registryCredentials"]![0]!["token"]!.GetValue<string>().Should().Be(DockerToken);
        snapshot.Library.ConfiguredProviders.Should().BeNull("every compiled-in provider stays present while the providers are not declared");
        snapshot.Gateway.Should().Be(new GatewaySettingsRow("ws://docker", "ws://kubernetes", "reeve", "ws://manual"));
    }

    [Fact]
    public void Settings_never_saved_are_all_defaults_with_no_url()
    {
        var snapshot = Build(new StoredWorkloadSettings(null, null, null, false));

        Same(snapshot.Library, new WorkloadOrchestratorSettings()).Should().BeTrue();
        snapshot.Gateway.Should().Be(GatewaySettingsRow.Empty);
    }

    [Fact]
    public void A_changed_row_changes_the_served_settings()
    {
        Build(Stored(Installation())).Library.ReconciliationPaused.Should().BeFalse();
        Build(Stored(Installation() with { ReconciliationPaused = true })).Library.ReconciliationPaused.Should().BeTrue();
    }

    [Fact]
    public void Only_declared_providers_are_served_while_the_providers_are_declared()
    {
        var stored = Stored(Installation() with { ConfiguredProviders = [DockerProvider.Id] });

        Build(stored, providersManaged: true).Library.ConfiguredProviders.Should().Equal(DockerProvider.Id);
        Build(stored).Library.ConfiguredProviders.Should().BeNull();
    }

    private StoredWorkloadSettings Stored(WorkloadOrchestratorSettings document)
    {
        var rows = WorkloadSettingsRows.From(protection.Protect(document));
        return new StoredWorkloadSettings(rows.ProvidersJson, rows.SelectionJson, rows.ConfiguredProvidersJson, document.ReconciliationPaused);
    }

    private WorkloadSettingsSnapshot Build(StoredWorkloadSettings stored, bool providersManaged = false) =>
        WorkloadsConfigGroup.Build(stored, protection, new ManagedWorkloadSettings(providersManaged, OrchestratorManaged: false));
}
