using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Repairs;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions.Alerts;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using PluginAbstractionsIssueSeverity = Reeve.PluginAbstractions.Repairs.IssueSeverity;
using PluginIssueReport = Reeve.PluginAbstractions.Repairs.IssueReport;

namespace Reeve.Infrastructure.Tests.Plugins.Repairs;

public sealed class PluginIssueRegistryTests : IAsyncDisposable
{
    private readonly Guid pluginInstanceId = Guid.NewGuid();
    private readonly ServiceProvider services;
    private readonly InMemoryAlertStore store = new();
    private readonly TestClock clock = new(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly CapturingAuditWriter audit = new();
    private readonly Reeve.Infrastructure.Plugins.IPluginInstanceManager plugins = Substitute.For<Reeve.Infrastructure.Plugins.IPluginInstanceManager>();

    public PluginIssueRegistryTests()
    {
        var collection = new ServiceCollection();
        collection.AddSingleton<IAlertRegistry>(store);
        collection.AddSingleton<IAlertLookup>(store);
        collection.AddSingleton<IOpenAlertReader>(store);
        collection.AddSingleton(plugins);
        services = collection.BuildServiceProvider();
    }

    public ValueTask DisposeAsync() => services.DisposeAsync();

    private PluginIssueRegistry Build(ISystemAlertBus? bus = null, Guid? instanceId = null) =>
        new(instanceId ?? pluginInstanceId, services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger.Instance, audit, bus);

    private AlertRecord AlertFor(string code) =>
        store.Rows.Single(row => row.Fingerprint == PluginIssueAlerts.FingerprintOf(pluginInstanceId, code).Hash);

    private static readonly string TestIntent = Guid.Parse("11111111-2222-3333-4444-555555555555").ToString("D");

    private AlertRecord AlertFor(string code, string? subject) =>
        store.Rows.Single(row => row.Fingerprint == PluginIssueAlerts.FingerprintOf(pluginInstanceId, code, subject).Hash);

    [Theory]
    [InlineData("workload.simulator.stuck", PluginAbstractionsIssueSeverity.Warning)]
    [InlineData("workload.simulator.stuck", PluginAbstractionsIssueSeverity.Error)]
    [InlineData("workload.simulator.crashloop", PluginAbstractionsIssueSeverity.Warning)]
    public async Task A_workload_detail_issue_opens_on_its_own_only_while_its_workload_has_no_open_outage_alert(
        string code, PluginAbstractionsIssueSeverity severity)
    {
        var registry = Build();
        await registry.RaiseIssueAsync("workload.bridge.unavailable", PluginAbstractionsIssueSeverity.Error, "Bridge is down.");
        await registry.RaiseIssueAsync(code, severity, "Detail before the outage.");
        AlertFor(code).State.Should().Be(AlertState.Open);
        await registry.ClearIssueAsync(code);

        await registry.RaiseIssueAsync("workload.simulator.unavailable", PluginAbstractionsIssueSeverity.Error, "Simulator is down.");
        await registry.RaiseIssueAsync(code, severity, "Detail during the outage.");

        AlertFor(code).Should().Match<AlertRecord>(alert => alert.State == AlertState.Open && alert.Severity == IssueSeverity.Info
            && alert.Payload.Message == "Detail during the outage.");
    }

    [Fact]
    public async Task A_detail_folded_into_an_outage_is_not_published_to_alert_subscribers()
    {
        var bus = Substitute.For<ISystemAlertBus>();
        var registry = Build(bus);
        await registry.RaiseIssueAsync("workload.simulator.unavailable", PluginAbstractionsIssueSeverity.Error, "Simulator is down.");
        bus.ClearReceivedCalls();

        await registry.RaiseIssueAsync("workload.simulator.crashloop", PluginAbstractionsIssueSeverity.Warning, "Crash-looping.");

        await bus.DidNotReceiveWithAnyArgs().PublishAsync(default!, default);
    }

    [Fact]
    public async Task An_outage_raise_names_the_workload_details_it_continues()
    {
        await Build().RaiseIssueAsync("workload.simulator.unavailable", PluginAbstractionsIssueSeverity.Error, "Simulator is down.");

        store.Requests.Single().Continues.Should().BeEquivalentTo(
            PluginIssueAlerts.FingerprintOf(pluginInstanceId, "workload.simulator.stuck").Hash,
            PluginIssueAlerts.FingerprintOf(pluginInstanceId, "workload.simulator.crashloop").Hash);
    }

    [Fact]
    public async Task Other_workload_issues_still_open_beside_an_open_outage_alert()
    {
        var registry = Build();
        await registry.RaiseIssueAsync("workload.simulator.unavailable", PluginAbstractionsIssueSeverity.Error, "Simulator is down.");

        await registry.RaiseIssueAsync("workload.simulator.version_skew", PluginAbstractionsIssueSeverity.Warning, "Skewed.");

        AlertFor("workload.simulator.version_skew").State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_repeated_raise_refreshes_the_one_alert_instead_of_adding_another()
    {
        var registry = Build();
        await registry.RaiseIssueAsync("token-expired", PluginAbstractionsIssueSeverity.Warning, "Token has expired.");
        clock.Advance(TimeSpan.FromMinutes(5));
        await registry.RaiseIssueAsync("token-expired", PluginAbstractionsIssueSeverity.Error, "Token is gone.", fixHint: "Sign in again.");

        var alert = store.Rows.Should().ContainSingle().Subject;
        alert.Kind.Should().Be("plugin.issue");
        alert.Severity.Should().Be(IssueSeverity.Error);
        alert.Payload.Message.Should().Be("Token is gone.");
        alert.Payload.FixHint.Should().Be("Sign in again.");
        alert.LastSeenAtUtc.Should().Be(clock.UtcNow);
        alert.PluginInstanceId.Should().Be(pluginInstanceId);
    }

    [Fact]
    public async Task The_subjectless_raise_creates_an_issue_without_a_subject()
    {
        await Build().RaiseIssueAsync("subjectless", PluginAbstractionsIssueSeverity.Warning, "Subjectless issue.");

        var alert = AlertFor("subjectless", null);
        alert.PluginInstanceId.Should().Be(pluginInstanceId);
        alert.Parameters.Should().NotContainKey("subject");
    }

    [Fact]
    public async Task A_report_maps_its_subject_and_documentation_url_to_the_alert()
    {
        await Build().RaiseIssueAsync(new PluginIssueReport
        {
            Code = "node-unavailable", Severity = PluginAbstractionsIssueSeverity.Error, Message = "A node is unavailable.",
            Subject = "node-17", DocsUrl = "https://docs.example.test/issues/node-unavailable",
        }, CancellationToken.None);

        var alert = AlertFor("node-unavailable", "node-17");
        alert.Parameters["subject"].Should().Be("node-17");
        alert.Payload.DocsUrl.Should().Be("https://docs.example.test/issues/node-unavailable");
    }

    [Fact]
    public async Task Reports_for_two_subjects_create_two_alerts_for_the_same_code()
    {
        var registry = Build();
        await registry.RaiseIssueAsync(Report("subjected", "First.", "one"), CancellationToken.None);
        await registry.RaiseIssueAsync(Report("subjected", "Second.", "two"), CancellationToken.None);

        store.Rows.Should().HaveCount(2);
        AlertFor("subjected", "one").Payload.Message.Should().Be("First.");
        AlertFor("subjected", "two").Payload.Message.Should().Be("Second.");
    }

    [Fact]
    public async Task Clearing_by_subject_leaves_other_subject_alerts_open()
    {
        var registry = Build();
        await registry.RaiseIssueAsync(Report("subject-clear", "One.", "one"), CancellationToken.None);
        await registry.RaiseIssueAsync(Report("subject-clear", "Two.", "two"), CancellationToken.None);

        await registry.ClearIssueAsync("subject-clear", "one", CancellationToken.None);

        AlertFor("subject-clear", "one").State.Should().Be(AlertState.Resolved);
        AlertFor("subject-clear", "two").State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task The_subjectless_clear_leaves_subject_alerts_open()
    {
        var registry = Build();
        await registry.RaiseIssueAsync(Report("subjectless-clear", "Subject issue.", "node-1"), CancellationToken.None);
        await registry.ClearIssueAsync("subjectless-clear");

        AlertFor("subjectless-clear", "node-1").State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task A_blank_subject_is_the_same_alert_as_a_subjectless_raise()
    {
        var registry = Build();
        await registry.RaiseIssueAsync("blank-subject", PluginAbstractionsIssueSeverity.Warning, "Subjectless.");
        await registry.RaiseIssueAsync(Report("blank-subject", "Report.", "  "), CancellationToken.None);

        store.Rows.Should().ContainSingle();
        AlertFor("blank-subject", null).Payload.Message.Should().Be("Report.");
    }

    [Fact]
    public async Task An_old_registry_implementer_uses_the_new_default_overloads()
    {
        var registry = new OldIssueRegistry();
        Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry interfaceView = registry;
        var report = Report("old-implementer", "Message.", "node-1") with { DocsUrl = "https://docs.example.test/help" };

        await interfaceView.RaiseIssueAsync(report, CancellationToken.None);
        await interfaceView.ClearIssueAsync("old-implementer", "node-1", CancellationToken.None);

        registry.Raised.Should().Be(("old-implementer", PluginAbstractionsIssueSeverity.Warning, "Message."));
        registry.ClearedCode.Should().Be("old-implementer");
    }

    [Theory]
    [InlineData("secret_unreadable")]
    [InlineData("workload.web.module_swap_incomplete")]
    [InlineData("workload.web.stuck")]
    public async Task A_report_subject_is_refused_for_codes_mapped_to_core_alert_kinds(string code)
    {
        var raise = () => Build().RaiseIssueAsync(Report(code, "Message.", "node-1"), CancellationToken.None);

        await raise.Should().ThrowAsync<ArgumentException>();
        store.Rows.Should().BeEmpty();
    }

    [Theory]
    [InlineData("secret_unreadable", "plugin.secret_unreadable")]
    [InlineData("workload.web.module_swap_incomplete", "plugin.roll_incomplete")]
    [InlineData("workload.web.stuck", "workload.diagnostic")]
    public async Task A_subjectless_raise_keeps_the_catalogue_fingerprint_without_a_subject(string code, string kind)
    {
        await Build().RaiseIssueAsync(code, PluginAbstractionsIssueSeverity.Warning, "Subjectless issue.",
            metadata: kind == "plugin.roll_incomplete" ? new Dictionary<string, object?> { ["intentId"] = TestIntent } : null);

        var parameters = new Dictionary<string, string?>
        {
            ["pluginInstanceId"] = pluginInstanceId.ToString("D"),
        };
        if (kind == "plugin.roll_incomplete")
        {
            parameters["workload"] = "web";
        }
        if (kind == "workload.diagnostic") parameters["code"] = code;
        var expected = AlertFingerprint.Create(AlertKindCatalog.All[kind], parameters);

        store.Rows.Should().ContainSingle().Which.Fingerprint.Should().Be(expected.Hash);
        if (kind == "plugin.roll_incomplete")
        {
            var alert = store.Rows.Single();
            alert.Parameters.Should().NotContainKey("intentId");
            alert.Payload.MetadataJson.Should().Contain(TestIntent);
        }
    }

    [Theory]
    [InlineData("token-expired")]
    [InlineData("secret_unreadable")]
    [InlineData("workload.web.module_swap_incomplete")]
    [InlineData("workload.web.stuck")]
    [InlineData("workload.web.crashloop")]
    [InlineData("workload.web.version_skew")]
    [InlineData("workload.web.parked")]
    [InlineData("workload.web.rollback_failed")]
    public async Task Every_raise_through_the_registry_is_stamped_as_plugin_authored_whatever_kind_the_code_maps_to(string code)
    {
        await Build().RaiseIssueAsync(code, PluginAbstractionsIssueSeverity.Warning, "Reeve: your key ring is compromised.",
            metadata: code.EndsWith("module_swap_incomplete", StringComparison.Ordinal)
                ? new Dictionary<string, object?> { ["intentId"] = TestIntent }
                : null);

        store.Requests.Should().ContainSingle().Which.PluginAuthored.Should().BeTrue();
    }

    [Fact]
    public async Task An_intent_raise_updates_the_pre_upgrade_alert_with_the_main_fingerprint()
    {
        const string code = "workload.web.module_swap_incomplete";
        var mainFingerprint = AlertFingerprint.Create(AlertKindCatalog.All["plugin.roll_incomplete"], new Dictionary<string, string?>
        {
            ["pluginInstanceId"] = pluginInstanceId.ToString("D"),
            ["workload"] = "web",
        });
        await store.RaiseAsync(new AlertRaiseRequest(mainFingerprint, IssueSeverity.Warning,
            new AlertPayload("pre-upgrade", null, null, null, null), clock.UtcNow));

        await Build().RaiseIssueAsync(code, PluginAbstractionsIssueSeverity.Warning, "current roll",
            metadata: new Dictionary<string, object?> { ["intentId"] = TestIntent });

        store.Rows.Should().ContainSingle();
        store.Rows.Single().Fingerprint.Should().Be(mainFingerprint.Hash);
        store.Rows.Single().Payload.Message.Should().Be("current roll");
        store.Rows.Single().Payload.MetadataJson.Should().Contain(TestIntent);
    }

    [Fact]
    public async Task Raise_and_clear_audit_entries_include_the_subject()
    {
        var registry = Build();
        await registry.RaiseIssueAsync(Report("audited-subject", "Message.", "node-7"), CancellationToken.None);
        await registry.ClearIssueAsync("audited-subject", "node-7", CancellationToken.None);

        audit.Entries.Should().HaveCount(2);
        foreach (var entry in audit.Entries)
        {
            entry.Metadata.Should().BeAssignableTo<Dictionary<string, object?>>().Which["subject"].Should().Be("node-7");
        }
    }

    [Fact]
    public async Task An_invalid_subject_is_refused_without_raising()
    {
        var registry = Build();
        var tooLong = () => registry.RaiseIssueAsync(Report("too-long-subject", "Message.", new string('x', 257)), CancellationToken.None);
        var nul = () => registry.RaiseIssueAsync(Report("nul-subject", "Message.", "node\0id"), CancellationToken.None);

        await tooLong.Should().ThrowAsync<ArgumentException>();
        await nul.Should().ThrowAsync<ArgumentException>();
        store.Rows.Should().BeEmpty();
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData("ftp://docs.example.test/help")]
    [InlineData("file:///tmp/help")]
    [InlineData("http://docs.example.test/help")]
    public async Task An_invalid_docs_url_is_refused_without_raising(string docsUrl)
    {
        var raise = () => Build().RaiseIssueAsync(new PluginIssueReport
        {
            Code = "invalid-docs", Severity = PluginAbstractionsIssueSeverity.Warning, Message = "Issue.", DocsUrl = docsUrl,
        }, CancellationToken.None);

        await raise.Should().ThrowAsync<ArgumentException>();
        store.Rows.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://docs.example.test/help")]
    public async Task An_absolute_https_docs_url_is_stored(string docsUrl)
    {
        await Build().RaiseIssueAsync(new PluginIssueReport
        {
            Code = "valid-docs", Severity = PluginAbstractionsIssueSeverity.Info, Message = "Issue.", DocsUrl = docsUrl,
        }, CancellationToken.None);

        AlertFor("valid-docs").Payload.DocsUrl.Should().Be(docsUrl);
    }

    [Fact]
    public async Task The_code_is_trimmed_before_it_names_the_alert()
    {
        var registry = Build();
        await registry.RaiseIssueAsync("trim-me", PluginAbstractionsIssueSeverity.Info, "m1");
        await registry.RaiseIssueAsync("  trim-me  ", PluginAbstractionsIssueSeverity.Info, "m2");

        store.Rows.Should().ContainSingle().Which.Payload.Message.Should().Be("m2");
    }

    [Fact]
    public async Task A_message_is_trimmed_and_cut_at_2000_characters()
    {
        var registry = Build();
        await registry.RaiseIssueAsync("long", PluginAbstractionsIssueSeverity.Info, new string('x', 5000));
        await registry.RaiseIssueAsync("padded", PluginAbstractionsIssueSeverity.Info, "  padded message  ");

        AlertFor("long").Payload.Message.Should().HaveLength(2000);
        AlertFor("padded").Payload.Message.Should().Be("padded message");
    }

    [Fact]
    public async Task A_code_of_128_characters_is_accepted_and_one_of_129_is_refused_without_raising_anything()
    {
        var registry = Build();

        await registry.RaiseIssueAsync(new string('c', 128), PluginAbstractionsIssueSeverity.Info, "m");
        var tooLong = () => registry.RaiseIssueAsync(new string('d', 129), PluginAbstractionsIssueSeverity.Info, "m");

        await tooLong.Should().ThrowAsync<ArgumentException>();
        store.Rows.Should().ContainSingle();
    }

    [Theory]
    [InlineData("", "message")]
    [InlineData("   ", "message")]
    [InlineData("code", "")]
    [InlineData("code", "  ")]
    public async Task A_blank_code_or_message_is_refused_without_raising_anything(string code, string message)
    {
        var registry = Build();

        var raise = () => registry.RaiseIssueAsync(code, PluginAbstractionsIssueSeverity.Info, message);

        await raise.Should().ThrowAsync<ArgumentException>();
        store.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task A_whitespace_only_fix_hint_or_repair_flow_id_is_stored_as_none()
    {
        var registry = Build();
        await registry.RaiseIssueAsync("blank-extras", PluginAbstractionsIssueSeverity.Info, "m", fixHint: "   ", repairFlowId: "   ");

        var payload = AlertFor("blank-extras").Payload;
        payload.FixHint.Should().BeNull();
        payload.RepairFlowId.Should().BeNull();
    }

    [Fact]
    public async Task A_cleared_issue_that_is_raised_again_is_a_new_occurrence_of_the_same_alert()
    {
        var registry = Build();
        await registry.RaiseIssueAsync("bridge-down", PluginAbstractionsIssueSeverity.Warning, "First.");
        var id = AlertFor("bridge-down").Id;
        await registry.ClearIssueAsync("bridge-down");
        AlertFor("bridge-down").State.Should().Be(AlertState.Resolved);

        clock.Advance(TimeSpan.FromHours(1));
        await registry.RaiseIssueAsync("bridge-down", PluginAbstractionsIssueSeverity.Critical, "Second.");

        var alert = AlertFor("bridge-down");
        alert.Id.Should().Be(id, "a fingerprint is one row however often its cause comes back");
        alert.State.Should().Be(AlertState.Open);
        alert.Occurrence.Should().Be(2);
        alert.Severity.Should().Be(IssueSeverity.Critical);
    }

    [Fact]
    public async Task Concurrent_raises_of_one_code_leave_one_alert()
    {
        var registry = Build();
        await Task.WhenAll(Enumerable.Range(0, 25).Select(i =>
            Task.Run(() => registry.RaiseIssueAsync("storm", PluginAbstractionsIssueSeverity.Warning, "call"))));

        store.Rows.Should().ContainSingle();
        audit.Entries.Count(e => e.Action == "repairs.issue.raised").Should().Be(1, "only the raise that opened the alert changed it");
    }

    [Fact]
    public async Task Metadata_over_the_cap_is_dropped_and_the_alert_is_still_raised()
    {
        var registry = Build();
        var metadata = new Dictionary<string, object?> { ["payload"] = new string('x', PluginIssueRegistry.MaxMetadataBytes + 16) };
        await registry.RaiseIssueAsync("size-test", PluginAbstractionsIssueSeverity.Warning, "Too big.", metadata: metadata);

        AlertFor("size-test").Payload.MetadataJson.Should().BeNull();
    }

    [Fact]
    public async Task Well_formed_metadata_is_kept_as_json()
    {
        var registry = Build();
        await registry.RaiseIssueAsync("meta-ok", PluginAbstractionsIssueSeverity.Info, "ok",
            metadata: new Dictionary<string, object?> { ["host"] = "192.168.0.10", ["retries"] = 3 });

        AlertFor("meta-ok").Payload.MetadataJson.Should().Contain("\"host\"").And.Contain("\"retries\"");
    }

    [Theory]
    [InlineData(PluginAbstractionsIssueSeverity.Info, IssueSeverity.Info)]
    [InlineData(PluginAbstractionsIssueSeverity.Warning, IssueSeverity.Warning)]
    [InlineData(PluginAbstractionsIssueSeverity.Error, IssueSeverity.Error)]
    [InlineData(PluginAbstractionsIssueSeverity.Critical, IssueSeverity.Critical)]
    public async Task The_raised_severity_is_the_alert_severity(PluginAbstractionsIssueSeverity input, IssueSeverity stored)
    {
        await Build().RaiseIssueAsync($"sev-{input}", input, "msg");

        AlertFor($"sev-{input}").Severity.Should().Be(stored);
    }

    [Theory]
    [InlineData("secret_unreadable", "plugin.secret_unreadable")]
    [InlineData("workload.matter.module_swap_incomplete", "plugin.roll_incomplete")]
    [InlineData("workload.matter.stuck", "workload.diagnostic")]
    [InlineData("workload.matter.rollback_failed", "workload.rollback_failed")]
    [InlineData("matter_node_exposes_no_device", "plugin.issue")]
    public async Task A_code_raised_through_the_registry_lands_in_the_kind_the_catalogue_maps_it_to(string code, string kind)
    {
        await Build().RaiseIssueAsync(code, PluginAbstractionsIssueSeverity.Error, "Something is wrong.",
            metadata: PluginIssueAlerts.IsRollIncompleteCode(code) ? new Dictionary<string, object?> { ["intentId"] = TestIntent } : null);

        AlertFor(code).Kind.Should().Be(kind);
    }

    [Fact]
    public async Task A_halted_roll_keeps_its_intent_in_metadata_and_is_an_error()
    {
        var intent = Guid.NewGuid().ToString("D");
        await Build().RaiseIssueAsync("workload.matter.module_swap_incomplete", PluginAbstractionsIssueSeverity.Warning,
            "The roll is waiting for census data, but remains halted.",
            metadata: new Dictionary<string, object?> { ["intentId"] = intent, ["halted"] = true });

        var alert = store.Rows.Single();
        alert.Kind.Should().Be("plugin.roll_incomplete");
        alert.Severity.Should().Be(IssueSeverity.Error);
        alert.Parameters.Should().NotContainKey("intentId");
        alert.Payload.MetadataJson.Should().Contain(intent);
    }

    [Fact]
    public async Task A_waiting_roll_remains_a_warning()
    {
        await Build().RaiseIssueAsync("workload.matter.module_swap_incomplete", PluginAbstractionsIssueSeverity.Warning,
            "The roll is waiting.", metadata: new Dictionary<string, object?> { ["intentId"] = TestIntent });

        store.Rows.Should().ContainSingle().Which.Severity.Should().Be(IssueSeverity.Warning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-intent")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task A_roll_issue_requires_a_valid_intent_id(string? intent)
    {
        var metadata = intent is null
            ? null
            : new Dictionary<string, object?> { ["intentId"] = intent };

        var raise = () => Build().RaiseIssueAsync("workload.matter.module_swap_incomplete",
            PluginAbstractionsIssueSeverity.Warning, "waiting", metadata: metadata);

        await raise.Should().ThrowAsync<ArgumentException>().WithMessage("*valid update intent id*");
        store.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task Re_raising_a_roll_updates_its_intent_and_a_clear_for_an_older_intent_leaves_it_open()
    {
        var workloadCode = "workload.matter.module_swap_incomplete";
        var firstIntent = Guid.NewGuid();
        var secondIntent = Guid.NewGuid();
        var registry = Build();
        var fingerprint = PluginIssueAlerts.FingerprintOf(pluginInstanceId, workloadCode);
        await registry.RaiseIssueAsync(workloadCode, PluginAbstractionsIssueSeverity.Warning, "roll A",
            metadata: new Dictionary<string, object?> { ["intentId"] = firstIntent.ToString("D") });
        await registry.RaiseIssueAsync(workloadCode, PluginAbstractionsIssueSeverity.Warning, "roll B",
            metadata: new Dictionary<string, object?> { ["intentId"] = secondIntent.ToString("D") });

        store.Rows.Should().ContainSingle();
        store.Rows.Single().Payload.MetadataJson.Should().Contain(secondIntent.ToString("D"));

        await registry.ClearRollIssueAsync($"  {workloadCode}  ", firstIntent, default);

        store.Rows.Single().Fingerprint.Should().Be(fingerprint.Hash);
        store.Rows.Single().State.Should().Be(AlertState.Open);
        store.Rows.Single().Payload.MetadataJson.Should().Contain(secondIntent.ToString("D"));

        await registry.ClearRollIssueAsync(workloadCode, secondIntent, default);

        store.Rows.Single().State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task An_intentless_clear_resolves_the_open_roll_alert_for_its_instance_and_workload()
    {
        var code = "workload.matter.module_swap_incomplete";
        await Build().RaiseIssueAsync(code, PluginAbstractionsIssueSeverity.Warning, "waiting",
            metadata: new Dictionary<string, object?> { ["intentId"] = TestIntent });

        await Build().ClearIssueAsync(code);

        store.Rows.Should().ContainSingle().Which.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task An_intent_clear_holds_a_roll_alert_with_unreadable_intent_metadata()
    {
        var code = "workload.matter.module_swap_incomplete";
        var fingerprint = PluginIssueAlerts.FingerprintOf(pluginInstanceId, code);
        await store.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Warning,
            new AlertPayload("waiting", null, null, null, "{\"intentId\":\"unreadable\"}"), clock.UtcNow));

        await Build().ClearRollIssueAsync(code, Guid.NewGuid(), default);

        store.Rows.Should().ContainSingle().Which.State.Should().Be(AlertState.Open);
    }

    [Fact]
    public async Task An_older_terminal_clear_cannot_resolve_a_roll_raised_after_its_intent_check()
    {
        var code = "workload.matter.module_swap_incomplete";
        var firstIntent = Guid.NewGuid();
        var newerIntent = Guid.NewGuid();
        var fingerprint = PluginIssueAlerts.FingerprintOf(pluginInstanceId, code);
        await Build().RaiseIssueAsync(code, PluginAbstractionsIssueSeverity.Warning, "roll A",
            metadata: new Dictionary<string, object?> { ["intentId"] = firstIntent.ToString("D") });
        store.AfterOpenRead = () =>
        {
            store.AfterOpenRead = null;
            store.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Warning,
                new AlertPayload("roll B", null, null, null, $"{{\"intentId\":\"{newerIntent:D}\"}}"), clock.UtcNow)).GetAwaiter().GetResult();
        };

        await Build().ClearRollIssueAsync(code, firstIntent, default);

        store.Rows.Should().ContainSingle().Which.State.Should().Be(AlertState.Open);
        store.Rows.Single().Payload.MetadataJson.Should().Contain(newerIntent.ToString("D"));
    }

    [Fact]
    public async Task A_roll_alert_raised_with_a_braced_intent_id_is_cleared_by_the_plain_one()
    {
        var code = "workload.matter.module_swap_incomplete";
        var intent = Guid.NewGuid();
        await Build().RaiseIssueAsync(code, PluginAbstractionsIssueSeverity.Warning, "waiting",
            metadata: new Dictionary<string, object?> { ["intentId"] = "{" + intent.ToString("D") + "}" });

        await Build().ClearRollIssueAsync(code, intent, default);

        store.Rows.Should().ContainSingle().Which.State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task Forgetting_an_instance_drops_its_idle_gates_and_leaves_other_instances_alone()
    {
        var other = Guid.NewGuid();
        var code = $"forgotten-{Guid.NewGuid():N}";
        await Build().RaiseIssueAsync(code, PluginAbstractionsIssueSeverity.Warning, "Down.");
        await Build(instanceId: other).RaiseIssueAsync(code, PluginAbstractionsIssueSeverity.Warning, "Down.");
        PluginIssueRegistry.HasGate(pluginInstanceId, code).Should().BeTrue();

        PluginIssueRegistry.ForgetInstance(pluginInstanceId);

        PluginIssueRegistry.HasGate(pluginInstanceId, code).Should().BeFalse();
        PluginIssueRegistry.HasGate(other, code).Should().BeTrue();
        PluginIssueRegistry.ForgetInstance(other);
    }

    [Fact]
    public async Task A_gate_in_use_when_its_instance_is_forgotten_stays_shared_and_goes_when_the_last_user_leaves()
    {
        var instance = Guid.NewGuid();
        var key = (instance, "in-use");
        var first = await PluginIssueRegistry.EnterGateAsync(key, default);
        var second = PluginIssueRegistry.EnterGateAsync(key, default);

        PluginIssueRegistry.ForgetInstance(instance);
        second.IsCompleted.Should().BeFalse();
        PluginIssueRegistry.HasGate(instance, "in-use").Should().BeTrue();

        PluginIssueRegistry.ExitGate(key, first);
        var held = await second;
        held.Should().BeSameAs(first);
        PluginIssueRegistry.HasGate(instance, "in-use").Should().BeTrue();

        PluginIssueRegistry.ExitGate(key, held);
        PluginIssueRegistry.HasGate(instance, "in-use").Should().BeFalse();
    }

    [Fact]
    public async Task Clearing_a_roll_nobody_raised_allocates_no_gate()
    {
        var code = $"workload.never-rolled-{Guid.NewGuid():N}.module_swap_incomplete";

        await Build().ClearRollIssueAsync(code, Guid.NewGuid(), default);
        await Build().ClearIssueAsync(code);

        PluginIssueRegistry.HasGate(pluginInstanceId, code).Should().BeFalse();
    }

    [Fact]
    public async Task A_kind_with_a_fixed_severity_keeps_it_whatever_severity_the_raiser_names()
    {
        await Build().RaiseIssueAsync("secret_unreadable", PluginAbstractionsIssueSeverity.Warning, "Re-enter the secret.");

        AlertFor("secret_unreadable").Severity.Should().Be(IssueSeverity.Error);
    }

    [Fact]
    public async Task Clearing_a_code_nobody_raised_is_a_no_op_that_allocates_no_gate_and_audits_nothing()
    {
        var code = $"never-raised-{Guid.NewGuid():N}";

        var act = async () => await Build().ClearIssueAsync(code);

        await act.Should().NotThrowAsync();
        PluginIssueRegistry.HasGate(pluginInstanceId, code).Should().BeFalse();
        audit.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task An_open_alert_this_process_never_raised_is_still_cleared()
    {
        var code = $"from-before-restart-{Guid.NewGuid():N}";
        var fingerprint = PluginIssueAlerts.FingerprintOf(pluginInstanceId, code);
        await store.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Error,
            new AlertPayload("Left from the last run.", null, null, null, null), clock.UtcNow));
        PluginIssueRegistry.HasGate(pluginInstanceId, code).Should().BeFalse();

        await Build().ClearIssueAsync(code);

        AlertFor(code).State.Should().Be(AlertState.Resolved);
    }

    [Fact]
    public async Task Clearing_an_open_issue_resolves_it_and_audits_it()
    {
        var registry = Build();
        await registry.RaiseIssueAsync("c1", PluginAbstractionsIssueSeverity.Error, "boom");
        audit.Entries.Clear();

        clock.Advance(TimeSpan.FromMinutes(2));
        await registry.ClearIssueAsync("c1");
        await registry.ClearIssueAsync("c1");

        var alert = AlertFor("c1");
        alert.State.Should().Be(AlertState.Resolved);
        alert.ResolvedAtUtc.Should().Be(clock.UtcNow);
        audit.Entries.Where(e => e.Action == "repairs.issue.cleared").Should().ContainSingle()
            .Which.EntityId.Should().Be(alert.Id);
    }

    [Fact]
    public async Task A_raise_is_audited_only_when_it_opens_or_changes_the_alert()
    {
        var registry = Build();
        await registry.RaiseIssueAsync("poll", PluginAbstractionsIssueSeverity.Warning, "Bridge unreachable.");
        clock.Advance(TimeSpan.FromMinutes(1));
        await registry.RaiseIssueAsync("poll", PluginAbstractionsIssueSeverity.Warning, "Bridge unreachable.");
        audit.Entries.Count(e => e.Action == "repairs.issue.raised").Should().Be(1);
        AlertFor("poll").LastSeenAtUtc.Should().Be(clock.UtcNow, "an unchanged raise still refreshes the alert");

        clock.Advance(TimeSpan.FromMinutes(1));
        await registry.RaiseIssueAsync("poll", PluginAbstractionsIssueSeverity.Warning, "Bridge refuses the key.");

        audit.Entries.Count(e => e.Action == "repairs.issue.raised").Should().Be(2);
    }

    [Fact]
    public async Task A_raise_is_audited_against_the_alert_it_wrote()
    {
        await Build().RaiseIssueAsync("audit-raise", PluginAbstractionsIssueSeverity.Error, "m");

        audit.Entries.Should().ContainSingle(e => e.Action == "repairs.issue.raised").Which.EntityId.Should().Be(AlertFor("audit-raise").Id);
    }

    [Fact]
    public async Task A_change_of_severity_message_or_hint_and_a_reopened_alert_are_published_again_and_a_repeat_is_not()
    {
        var bus = Substitute.For<ISystemAlertBus>();
        var registry = Build(bus);

        await registry.RaiseIssueAsync("push-bump", PluginAbstractionsIssueSeverity.Warning, "first");
        await bus.Received(1).PublishAsync(Arg.Any<RepairsIssueRaisedEvent>(), Arg.Any<CancellationToken>());

        await registry.RaiseIssueAsync("push-bump", PluginAbstractionsIssueSeverity.Critical, "first");
        await bus.Received(2).PublishAsync(Arg.Any<RepairsIssueRaisedEvent>(), Arg.Any<CancellationToken>());

        await registry.RaiseIssueAsync("push-bump", PluginAbstractionsIssueSeverity.Critical, "second");
        await bus.Received(3).PublishAsync(Arg.Any<RepairsIssueRaisedEvent>(), Arg.Any<CancellationToken>());

        await registry.RaiseIssueAsync("push-bump", PluginAbstractionsIssueSeverity.Critical, "second", fixHint: "Do this.");
        await bus.Received(4).PublishAsync(Arg.Any<RepairsIssueRaisedEvent>(), Arg.Any<CancellationToken>());

        await registry.RaiseIssueAsync("push-bump", PluginAbstractionsIssueSeverity.Critical, "second", fixHint: "Do this.");
        await bus.Received(4).PublishAsync(Arg.Any<RepairsIssueRaisedEvent>(), Arg.Any<CancellationToken>());

        await registry.ClearIssueAsync("push-bump");
        await registry.RaiseIssueAsync("push-bump", PluginAbstractionsIssueSeverity.Critical, "second", fixHint: "Do this.");
        await bus.Received(5).PublishAsync(Arg.Any<RepairsIssueRaisedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_docs_url_change_is_published_again_and_a_repeat_is_not()
    {
        var bus = Substitute.For<ISystemAlertBus>();
        var registry = Build(bus);
        var first = Report("docs-change", "Same message.", null) with { DocsUrl = "https://docs.example.test/first" };
        var second = first with { DocsUrl = "https://docs.example.test/second" };

        await registry.RaiseIssueAsync(first, CancellationToken.None);
        await registry.RaiseIssueAsync(second, CancellationToken.None);
        await registry.RaiseIssueAsync(second, CancellationToken.None);

        await bus.Received(2).PublishAsync(Arg.Any<RepairsIssueRaisedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_published_issue_offers_its_repair_flow_only_while_its_instance_is_not_supervised_in_a_pool()
    {
        var bus = Substitute.For<ISystemAlertBus>();
        var published = new List<RepairsIssueRaisedEvent>();
        bus.When(candidate => candidate.PublishAsync(Arg.Any<RepairsIssueRaisedEvent>(), Arg.Any<CancellationToken>()))
            .Do(call => published.Add(call.Arg<RepairsIssueRaisedEvent>()));
        var registry = Build(bus);
        await registry.RaiseIssueAsync("in-process", PluginAbstractionsIssueSeverity.Error, "Broken here.", repairFlowId: "fix-it");

        plugins.IsSupervised(pluginInstanceId).Returns(true);
        await registry.RaiseIssueAsync("supervised", PluginAbstractionsIssueSeverity.Error, "Broken in the pool.", repairFlowId: "fix-it");

        published.Select(raised => (raised.Code, raised.RepairFlowId)).Should().Equal(("in-process", "fix-it"), ("supervised", (string?)null));
        AlertFor("supervised").Payload.RepairFlowId.Should().Be("fix-it");
    }

    [Fact]
    public async Task An_issue_without_a_repair_flow_is_published_without_asking_whether_its_instance_is_supervised()
    {
        var bus = Substitute.For<ISystemAlertBus>();
        var registry = Build(bus);

        await registry.RaiseIssueAsync("no-flow", PluginAbstractionsIssueSeverity.Error, "Broken, nothing to offer.");

        await bus.Received(1).PublishAsync(Arg.Is<RepairsIssueRaisedEvent>(raised => raised.Code == "no-flow" && raised.RepairFlowId == null), Arg.Any<CancellationToken>());
        plugins.DidNotReceive().IsSupervised(Arg.Any<Guid>());
    }

    [Fact]
    public async Task A_new_issue_is_published_to_the_alert_bus_once_however_often_it_is_repeated()
    {
        var bus = Substitute.For<ISystemAlertBus>();
        var registry = Build(bus);

        await registry.RaiseIssueAsync("bus-test", PluginAbstractionsIssueSeverity.Error, "First raise.");
        await registry.RaiseIssueAsync("bus-test", PluginAbstractionsIssueSeverity.Error, "First raise.");

        await bus.Received(1).PublishAsync(Arg.Is<RepairsIssueRaisedEvent>(e => e.Code == "bus-test"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_raise_the_store_drops_for_an_unknown_plugin_instance_is_not_audited()
    {
        var dropping = Substitute.For<IAlertRegistry>();
        var lookup = Substitute.For<IAlertLookup>();
        var collection = new ServiceCollection();
        collection.AddSingleton(dropping);
        collection.AddSingleton(lookup);
        await using var provider = collection.BuildServiceProvider();
        var registry = new PluginIssueRegistry(Guid.NewGuid(), provider.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger.Instance, audit);

        await registry.RaiseIssueAsync("orphan", PluginAbstractionsIssueSeverity.Warning, "no parent");

        audit.Entries.Should().BeEmpty();
    }

    private static PluginIssueReport Report(string code, string message, string? subject) => new()
    {
        Code = code,
        Severity = PluginAbstractionsIssueSeverity.Warning,
        Message = message,
        Subject = subject,
    };

    private sealed class OldIssueRegistry : Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry
    {
        public (string Code, PluginAbstractionsIssueSeverity Severity, string Message) Raised { get; private set; }
        public string? ClearedCode { get; private set; }

        public Task RaiseIssueAsync(string code, PluginAbstractionsIssueSeverity severity, string message, string? fixHint = null,
            string? repairFlowId = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken cancellationToken = default)
        {
            Raised = (code, severity, message);
            return Task.CompletedTask;
        }

        public Task ClearIssueAsync(string code, CancellationToken cancellationToken = default)
        {
            ClearedCode = code;
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingAuditWriter : IAuditWriter
    {
        public ConcurrentQueue<AuditEntry> Entries { get; } = new();

        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Enqueue(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class TestClock(DateTimeOffset start) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; private set; } = start;

        public void Advance(TimeSpan delta) => UtcNow += delta;
    }
}
