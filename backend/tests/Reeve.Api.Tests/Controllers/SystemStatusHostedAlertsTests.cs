using AwesomeAssertions;
using Reeve.Api.Controllers;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;

namespace Reeve.Api.Tests.Controllers;

public sealed class SystemStatusHostedAlertsTests
{
    private static readonly string[] BuiltByTheSpa = ["roll"];

    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    private static bool CanNeedAttention(AlertKindDefinition kind)
    {
        var record = new AlertRecord(Guid.NewGuid(), "fp", kind.Code, new Dictionary<string, string>(), null, kind.Severity ?? IssueSeverity.Error, kind.Lifecycle,
            new AlertPayload("message", null, null, null, null), true, AlertState.Open, 1, 1, Epoch, Epoch, null, 1, Epoch, null, null, null, null);
        return AlertRules.NeedsAttention(record, [], Epoch);
    }

    public static TheoryData<string> KindsTheBadgeCounts()
    {
        var data = new TheoryData<string>();
        foreach (var kind in AlertKindCatalog.All.Values.Where(CanNeedAttention)) data.Add(kind.Code);
        return data;
    }

    private static IReadOnlySet<string> Holding(string permission) => new HashSet<string>([permission], StringComparer.Ordinal);

    private static IReadOnlyList<SystemStatusBox> PageFor(IReadOnlySet<string> permissions, string state = "Ok") =>
        SystemStatusBoxAccess.Filter(permissions).Select(id => new SystemStatusBox(id, state, "As read")).ToArray();

    [Theory]
    [MemberData(nameof(KindsTheBadgeCounts))]
    public void An_alert_a_tab_badge_counts_makes_exactly_the_box_that_shows_it_ask_for_attention(string code)
    {
        var kind = AlertKindCatalog.All[code];
        var permissions = Holding(kind.ViewPermission);
        var counts = new Dictionary<string, int> { [code] = 1 };

        var page = PageFor(permissions).Select(box => SystemStatusHostedAlerts.Apply(box, counts)).ToArray();

        var asking = page.Where(box => box.State == "Attention").Select(box => box.Id).ToArray();
        if (BuiltByTheSpa.Contains(kind.BoxId)) asking.Should().BeEmpty("the SPA builds this box from the alerts filed under it");
        else asking.Should().ContainSingle("a viewer who may see the alert gets the one box that shows it, and it asks for attention").Which.Should().Be(kind.BoxId);
        StatusBoxCatalog.AreaOf(kind.BoxId).Should().Be(kind.Box);
    }

    [Theory]
    [MemberData(nameof(KindsTheBadgeCounts))]
    public void A_box_that_cannot_be_read_stays_unavailable_and_still_names_the_alerts_filed_under_it(string code)
    {
        var kind = AlertKindCatalog.All[code];
        if (BuiltByTheSpa.Contains(kind.BoxId)) return;
        var unavailable = new SystemStatusBox(kind.BoxId, "Unavailable", "Cannot be read");

        SystemStatusHostedAlerts.Apply(unavailable, new Dictionary<string, int> { [code] = 1 }).Should().Be(unavailable);
        SystemStatusHostedAlerts.CountOf(kind.BoxId, new Dictionary<string, int> { [code] = 1 }).Should().Be(1, "the page lists them by the same box id, so they are counted where they are shown");
    }

    [Fact]
    public void Every_box_a_kind_is_filed_under_is_one_the_page_builds_or_the_spa_does()
    {
        var built = SystemStatusBoxAccess.Filter(new HashSet<string>(AlertKindCatalog.All.Values.Select(kind => kind.ViewPermission), StringComparer.Ordinal))
            .Concat(BuiltByTheSpa).ToHashSet(StringComparer.Ordinal);

        AlertKindCatalog.All.Values.Select(kind => kind.BoxId).Distinct().Should().NotBeEmpty().And.OnlyContain(id => built.Contains(id));
    }

    [Fact]
    public void A_box_that_already_asks_for_attention_keeps_its_state_and_says_how_many_alerts_are_filed_under_it()
    {
        var counts = new Dictionary<string, int> { ["workload.volumes_awaiting_decision"] = 1, ["workload.diagnostic"] = 2 };

        var box = SystemStatusHostedAlerts.Apply(new SystemStatusBox("workloads", "Attention", "1 volumes awaiting a decision · 2 volumes"), counts);

        box.State.Should().Be("Attention");
        box.Fact.Should().StartWith("1 volumes awaiting a decision").And.EndWith("3 items need attention");
    }

    [Fact]
    public void A_box_whose_fact_already_counts_its_alerts_is_not_told_twice()
    {
        var counts = new Dictionary<string, int> { ["egress.denied"] = 2 };
        var box = new SystemStatusBox("egress", "Attention", SystemStatusDecisions.AttentionPhrase(2));

        SystemStatusHostedAlerts.Apply(box, counts).Should().Be(box);
    }

    [Fact]
    public void A_box_keeps_its_own_fact_and_detail_beside_the_alert_it_now_reports()
    {
        var detail = new SystemCertificatesDetail([]);

        var box = SystemStatusHostedAlerts.Apply(new SystemStatusBox("certificates", "Ok", "0 certificates", detail), new Dictionary<string, int> { ["tls.certificate_rejected"] = 1 });

        box.Fact.Should().StartWith("0 certificates").And.Contain("needs attention");
        box.Detail.Should().BeSameAs(detail);
    }

    [Fact]
    public void A_box_that_hosts_no_alert_kind_or_has_none_needing_attention_is_left_as_it_is()
    {
        var version = new SystemStatusBox("version", "Ok", "5.4.1 on every replica");
        var certificates = new SystemStatusBox("certificates", "Ok", "1 certificate");

        SystemStatusHostedAlerts.Apply(version, AlertKindCatalog.All.Keys.ToDictionary(code => code, _ => 1)).Should().Be(version);
        SystemStatusHostedAlerts.Apply(certificates, new Dictionary<string, int>()).Should().Be(certificates);
    }

    [Fact]
    public void When_the_alerts_cannot_be_counted_a_box_that_hosts_alerts_is_unavailable_never_healthy()
    {
        SystemStatusHostedAlerts.WhenCountsAreUnavailable(new SystemStatusBox("plugins", "Ok", "14 instances healthy")).State.Should().Be("Unavailable");
        SystemStatusHostedAlerts.WhenCountsAreUnavailable(new SystemStatusBox("version", "Ok", "5.4.1")).State.Should().Be("Ok");
    }
}
