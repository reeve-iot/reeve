using AwesomeAssertions;
using Reeve.Domain.Alerts;

namespace Reeve.Domain.Tests.Alerts;

public sealed class PluginIssueAlertsTests
{
    private static readonly Guid Instance = Guid.Parse("aabbccdd-1111-2222-3333-444455556666");

    [Theory]
    [InlineData("secret_unreadable", "plugin.secret_unreadable")]
    [InlineData("workload.web.module_swap_incomplete", "plugin.roll_incomplete")]
    [InlineData("workload.web.stuck", "workload.diagnostic")]
    [InlineData("workload.web.crashloop", "workload.diagnostic")]
    [InlineData("workload.web.version_skew", "workload.diagnostic")]
    [InlineData("workload.web.parked", "workload.diagnostic")]
    [InlineData("workload.web.rollback_failed", "workload.rollback_failed")]
    [InlineData("workload.web.unheard_of", "plugin.issue")]
    [InlineData("node-lost", "plugin.issue")]
    public void A_code_is_raised_as_the_kind_that_owns_it(string code, string kind) =>
        (PluginIssueAlerts.FingerprintOf(Instance, code).Canonical + "|").Should().StartWith(kind + "|");

    [Theory]
    [InlineData("workload..stuck")]
    [InlineData("workload. .module_swap_incomplete")]
    public void A_workload_code_naming_no_workload_is_a_plain_plugin_issue(string code) =>
        PluginIssueAlerts.FingerprintOf(Instance, code).Canonical.Should().StartWith("plugin.issue|");

    [Fact]
    public void A_roll_alert_is_keyed_by_workload_so_two_workloads_of_one_instance_do_not_share_one()
    {
        var web = PluginIssueAlerts.FingerprintOf(Instance, "workload.web.module_swap_incomplete");
        var worker = PluginIssueAlerts.FingerprintOf(Instance, "workload.worker.module_swap_incomplete");

        web.Hash.Should().NotBe(worker.Hash);
        web.Hash.Should().Be("c59203dc8b3bbfc758396c4ac3aa3c1fab7129a3cdf90e0d58affc05281fdf2e");
    }

    [Fact]
    public void A_diagnostic_alert_is_keyed_by_the_full_code()
    {
        PluginIssueAlerts.FingerprintOf(Instance, "workload.web.stuck").Hash
            .Should().NotBe(PluginIssueAlerts.FingerprintOf(Instance, "workload.web.crashloop").Hash);
    }

    [Fact]
    public void A_subject_separates_two_plain_issues_with_one_code()
    {
        PluginIssueAlerts.FingerprintOf(Instance, "node-lost", "a").Hash
            .Should().NotBe(PluginIssueAlerts.FingerprintOf(Instance, "node-lost", "b").Hash);
    }

    [Theory]
    [InlineData("secret_unreadable")]
    [InlineData("workload.web.module_swap_incomplete")]
    [InlineData("workload.web.stuck")]
    public void Core_mapped_codes_reject_subjects(string code)
    {
        PluginIssueAlerts.IsCoreMappedCode(code).Should().BeTrue();
        FluentActions.Invoking(() => PluginIssueAlerts.FingerprintOf(Instance, code, "node-a"))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void The_instance_id_is_part_of_every_fingerprint()
    {
        PluginIssueAlerts.FingerprintOf(Instance, "node-lost").Hash
            .Should().NotBe(PluginIssueAlerts.FingerprintOf(Guid.NewGuid(), "node-lost").Hash);
    }

    [Fact]
    public void A_blank_code_is_refused() =>
        FluentActions.Invoking(() => PluginIssueAlerts.FingerprintOf(Instance, " ")).Should().Throw<ArgumentException>();
}
