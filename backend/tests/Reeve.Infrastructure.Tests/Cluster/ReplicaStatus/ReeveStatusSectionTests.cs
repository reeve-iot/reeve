using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Secrets;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Tests.Cluster.ReplicaStatus;

public sealed class ReeveStatusSectionTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 9, 8, 0, 0, TimeSpan.Zero);
    private readonly IPluginFaultSnapshot plugins = Substitute.For<IPluginFaultSnapshot>();
    private readonly ISafeModeState safeMode = Substitute.For<ISafeModeState>();
    private readonly PluginStartupState startup = new();
    private readonly ISecretProviderRegistry registry = Substitute.For<ISecretProviderRegistry>();
    private readonly SecretProviderHealthSnapshot providers = new();
    private readonly SecretDiagnosticsSnapshot diagnostics = new();
    private readonly HeldUnitKinds held = new();
    private readonly Reeve.Infrastructure.Configuration.Managed.ManagedConfigurationReporter configurationErrors = new(TimeProvider.System);
    private readonly ReplicaProcessIdentity process;

    public ReeveStatusSectionTests()
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("reeve-0");
        process = new ReplicaProcessIdentity(replica);
        plugins.Faulted().Returns([]);
        plugins.WaitingForSecret().Returns([]);
        plugins.HealthAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<PluginInstanceHealthStatus>());
    }

    private ReeveStatusSection Section() => new(process, safeMode, plugins, startup, registry, providers, diagnostics, held, configurationErrors, new Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotDeclarations([]));

    [Fact]
    public void The_section_carries_what_the_replica_holds_back()
    {
        var instance = Guid.NewGuid();
        plugins.Faulted().Returns([new FaultedPluginStatus(instance, "matter", "no module")]);
        providers.Set("vault", "degraded", "timed out", Start.AddSeconds(-20));
        providers.Set("file", "healthy", null, Start.AddSeconds(-20));
        diagnostics.RecordScan(2, Start.AddMinutes(-1));
        safeMode.IsActive.Returns(true);
        safeMode.Reason.Returns("3 consecutive boot failures");

        var values = Section().Collect();

        values.ProcessId.Should().Be(process.Local.ProcessId);
        values.SafeMode.Should().BeTrue();
        values.SafeModeReason.Should().Be("3 consecutive boot failures");
        values.FaultedPlugins.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
        values.SecretProviders.Select(p => (p.ProviderId, p.IsUnhealthy)).Should().Equal(("file", false), ("vault", true));
        values.UnresolvedSecretReferences.Should().Be(2);
        values.UnresolvedSecretReferencesScannedAtUtc.Should().Be(Start.AddMinutes(-1));
    }

    [Fact]
    public async Task What_the_library_collects_reads_back_as_the_same_report_with_the_members_identity_and_age()
    {
        var instance = Guid.NewGuid();
        plugins.Faulted().Returns([new FaultedPluginStatus(instance, "matter", "no module")]);
        providers.Set("vault", "degraded", "timed out", Start);
        held.Add("helper-time-tick");
        diagnostics.RecordScan(0, Start);
        var section = Section();

        var collected = await section.CollectAsync(CancellationToken.None);
        var wire = JsonSerializer.SerializeToElement(collected.Values);
        var report = ReeveStatusValues.Parse(wire)!.ToReport("reeve-0", "1.4.2+abc1234", Start.AddSeconds(3));

        collected.Name.Should().Be(section.Name);
        report.ReplicaId.Should().Be("reeve-0");
        report.BuildVersion.Should().Be("1.4.2+abc1234");
        report.ReportedAtUtc.Should().Be(Start.AddSeconds(3));
        report.ProcessId.Should().Be(process.Local.ProcessId);
        report.FaultedPlugins.Should().ContainSingle().Which.Should().Be(new FaultedPluginStatus(instance, "matter", "no module"));
        report.SecretProviders.Should().ContainSingle().Which.IsUnhealthy.Should().BeTrue();
        report.HeldUnitKinds.Should().Equal("helper-time-tick");
        report.UnresolvedSecretReferences.Should().Be(0);
    }

    [Fact]
    public async Task Each_running_plugins_own_health_report_reaches_the_peers_and_a_long_message_is_cut()
    {
        var instance = Guid.NewGuid();
        plugins.HealthAsync(Arg.Any<CancellationToken>()).Returns([new PluginInstanceHealthStatus(instance, "Healthy", new string('x', 400))]);

        var collected = await Section().CollectAsync(CancellationToken.None);
        var report = ReeveStatusValues.Parse(JsonSerializer.SerializeToElement(collected.Values))!.ToReport("reeve-0", "8.2.3", Start);

        var health = report.PluginHealth.Should().ContainSingle().Subject;
        health.InstanceId.Should().Be(instance);
        health.Status.Should().Be("Healthy");
        health.Message!.Length.Should().BeLessThan(400);
    }

    [Fact]
    public void A_section_of_a_build_that_publishes_no_plugin_health_reads_as_no_report_about_any_instance()
    {
        var values = Section().Collect() with { PluginHealth = null };

        var report = ReeveStatusValues.Parse(JsonSerializer.SerializeToElement(values.ToSectionValues()))!.ToReport("reeve-0", "8.2.2", Start);

        report.PluginHealth.Should().BeNull();
    }

    [Fact]
    public void A_section_that_lacks_the_values_is_no_report()
    {
        var parsed = ReeveStatusValues.Parse(JsonSerializer.SerializeToElement(new { safeMode = true }));

        parsed.Should().BeNull();
    }

    [Fact]
    public void A_reference_scan_that_has_not_completed_is_reported_as_unknown_not_as_zero()
    {
        Section().Collect().UnresolvedSecretReferences.Should().BeNull();
    }

    [Fact]
    public void Plugin_faults_are_not_known_until_the_boot_start_of_the_instances_has_settled()
    {
        var section = Section();

        section.Collect().PluginFaultsKnown.Should().BeFalse();

        startup.MarkSettled();
        section.Collect().PluginFaultsKnown.Should().BeTrue();
    }

    [Fact]
    public void Provider_health_is_not_known_until_every_registered_provider_has_been_checked()
    {
        var vault = Substitute.For<ISecretProvider>();
        vault.Id.Returns("vault");
        var file = Substitute.For<ISecretProvider>();
        file.Id.Returns("file");
        registry.Providers.Returns([vault, file]);
        var section = Section();

        section.Collect().SecretProvidersKnown.Should().BeFalse();

        providers.Set("vault", "healthy", null, Start);
        section.Collect().SecretProvidersKnown.Should().BeFalse("one provider is still unchecked");

        providers.Set("file", "healthy", null, Start);
        section.Collect().SecretProvidersKnown.Should().BeTrue();
    }

    [Fact]
    public void A_replica_with_no_secret_provider_has_nothing_unknown_about_provider_health()
    {
        registry.Providers.Returns([]);

        Section().Collect().SecretProvidersKnown.Should().BeTrue();
    }

    [Fact]
    public void The_section_names_the_unit_kinds_this_replica_holds_as_they_change()
    {
        var section = Section();
        section.Collect().HeldUnitKinds.Should().BeEmpty();

        held.Add("helper-time-tick");
        held.Add("plugin-artifact-store");
        section.Collect().HeldUnitKinds.Should().Equal("helper-time-tick", "plugin-artifact-store");

        held.Remove("helper-time-tick");
        section.Collect().HeldUnitKinds.Should().Equal("plugin-artifact-store");
    }

    [Fact]
    public void A_nul_in_a_reason_is_replaced_so_the_database_accepts_the_section()
    {
        safeMode.IsActive.Returns(true);
        safeMode.Reason.Returns("boot\0failed");
        plugins.Faulted().Returns([new FaultedPluginStatus(Guid.NewGuid(), "matter", "no\0module")]);

        var values = Section().Collect();

        values.SafeModeReason.Should().NotContain("\0");
        values.FaultedPlugins.Single().Message.Should().NotContain("\0");
    }

    [Fact]
    public void A_long_reason_is_cut_so_a_section_stays_small()
    {
        safeMode.IsActive.Returns(true);
        safeMode.Reason.Returns(new string('r', 5000));
        plugins.Faulted().Returns([new FaultedPluginStatus(Guid.NewGuid(), "matter", new string('m', 5000))]);

        var values = Section().Collect();

        values.SafeModeReason!.Length.Should().Be(ReeveStatusSection.SingleReasonLength);
        values.FaultedPlugins.Single().Message.Length.Should().Be(ReeveStatusSection.TextLength);
    }

    [Fact]
    public void The_open_managed_configuration_errors_are_reported_and_an_empty_list_means_none()
    {
        Section().Collect().ManagedConfigurationErrors.Should().BeEmpty();

        configurationErrors.Invalid("egress", new string('x', 5000));
        var values = Section().Collect();

        var error = values.ManagedConfigurationErrors!.Should().ContainSingle().Subject;
        error.Feature.Should().Be("egress");
        error.Reason.Length.Should().Be(ReeveStatusSection.SingleReasonLength);
    }

    [Fact]
    public async Task A_declaration_waiting_for_a_restart_reaches_the_report_and_an_empty_list_means_none()
    {
        (await Report()).ManagedConfigurationAwaitingRestart.Should().BeEmpty();

        configurationErrors.RestartNeeded("capabilities", "Managed:Capabilities changed after the start; it applies at the next restart");

        var waiting = (await Report()).ManagedConfigurationAwaitingRestart!.Should().ContainSingle().Subject;
        waiting.Feature.Should().Be("capabilities");
        waiting.Reason.Should().Contain("Managed:Capabilities");
    }

    private async Task<Reeve.Application.ReplicaStatus.ReplicaStatusReport> Report()
    {
        var collected = await Section().CollectAsync(CancellationToken.None);
        return ReeveStatusValues.Parse(JsonSerializer.SerializeToElement(collected.Values))!.ToReport("reeve-0", "1.0.0", Start);
    }

    [Fact]
    public async Task The_guidance_at_the_end_of_a_configuration_error_survives_the_wire_to_the_report()
    {
        const string Guidance = " Restart this replica to try again.";
        configurationErrors.Invalid("egress", new string('x', 400) + Guidance);
        safeMode.IsActive.Returns(true);
        safeMode.Reason.Returns(new string('s', 400) + Guidance);

        var collected = await Section().CollectAsync(CancellationToken.None);
        var report = ReeveStatusValues.Parse(JsonSerializer.SerializeToElement(collected.Values))!.ToReport("reeve-0", "1.0.0", Start);

        report.ManagedConfigurationErrors!.Single().Reason.Should().EndWith(Guidance);
        report.SafeModeReason.Should().EndWith(Guidance);
    }
}
