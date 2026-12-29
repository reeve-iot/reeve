using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Alerts;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions.Repairs;
using IssueSeverity = Reeve.PluginAbstractions.Repairs.IssueSeverity;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class CollapseStuckAlertsTests
{
    private static readonly Guid Instance = Guid.NewGuid();
    private static readonly Guid SourceId = Guid.NewGuid();
    private static readonly Guid DeviceId = Guid.NewGuid();

    private readonly ICollapseStuckFacts facts = Substitute.For<ICollapseStuckFacts>();
    private readonly FakeIssues issues = new();
    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();
    private readonly IMaintenanceGrain maintenance = Substitute.For<IMaintenanceGrain>();

    private CollapseStuckAlerts Create()
    {
        facts.ReadAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new CollapseStuckFacts(Instance, "strip", "Strip", ["Plug A", "Plug B"]));
        facts.ReadStuckJobsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        cluster.Grains.GetGrain<IMaintenanceGrain>(0).Returns(maintenance);
        return new CollapseStuckAlerts(facts, issues, issues, new DeviceFollowUpsRequest(cluster), NullLogger<CollapseStuckAlerts>.Instance);
    }

    private static DeviceModelJob Job(int attempts, Guid? sourceId = null)
    {
        var request = new CollapseRequest(Instance, "strip", [new CollapseReplacement("plug-a", null, null, "strip", 1)], ["plug-b"]);
        var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Collapse, sourceId ?? SourceId, DeviceId,
            CollapseWithRehome.WriteRequest(request), null, null, null, DateTimeOffset.UtcNow);
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.Attempts))!.SetValue(job, attempts);
        return job;
    }

    private void LiveJobs(params Guid[] live)
        => facts.ReadLiveJobIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(live.ToHashSet());

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task A_collapse_that_has_not_reached_the_fifth_attempt_raises_nothing(int attempts)
    {
        await Create().RaiseAsync(Job(attempts), "boom", CancellationToken.None);

        issues.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task The_fifth_attempt_raises_an_error_on_the_reporting_instance_naming_the_devices_and_the_error()
    {
        var job = Job(5);

        await Create().RaiseAsync(job, "sources changed", CancellationToken.None);

        var (key, report) = issues.Open.Should().ContainSingle().Subject;
        key.Should().Be((Instance, CollapseStuckAlerts.Code, job.Id.ToString("D")));
        report.Severity.Should().Be(IssueSeverity.Error);
        report.Message.Should().Contain("'Strip'").And.Contain("'Plug A', 'Plug B'").And.Contain("sources changed");
    }

    [Fact]
    public async Task Later_failed_attempts_refresh_the_same_issue_and_leave_its_message_unchanged()
    {
        var service = Create();
        var job = Job(5);

        await service.RaiseAsync(job, "same error", CancellationToken.None);
        var first = issues.Open.Values.Single().Message;
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.Attempts))!.SetValue(job, 6);
        await service.RaiseAsync(job, "same error", CancellationToken.None);

        issues.Open.Should().ContainSingle().Which.Value.Message.Should().Be(first);
        issues.Raises.Should().Be(2);
    }

    [Fact]
    public async Task A_collapse_whose_reporting_source_is_gone_raises_nothing()
    {
        var service = Create();
        facts.ReadAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns((CollapseStuckFacts?)null);

        await service.RaiseAsync(Job(7), "boom", CancellationToken.None);

        issues.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failing_registry_never_reaches_the_caller()
    {
        var service = Create();
        issues.FailNext = true;

        var raise = () => service.RaiseAsync(Job(5), "boom", CancellationToken.None);

        await raise.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Two_stuck_collapses_are_two_issues_and_completing_one_leaves_the_other()
    {
        var service = Create();
        var first = Job(5);
        var second = Job(6);
        await service.RaiseAsync(first, "boom", CancellationToken.None);
        await service.RaiseAsync(second, "boom", CancellationToken.None);

        issues.Open.Should().HaveCount(2);
        await service.ClearAsync(first, CancellationToken.None);

        issues.Open.Keys.Should().ContainSingle().Which.Subject.Should().Be(second.Id.ToString("D"));
    }

    [Fact]
    public async Task Completing_a_collapse_clears_its_issue_even_when_the_source_is_gone_and_touches_no_other_alert()
    {
        var service = Create();
        var job = Job(5);
        await service.RaiseAsync(job, "boom", CancellationToken.None);
        issues.Add(Instance, "device.report_rejected", job.Id.ToString("D"));
        facts.ReadAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns((CollapseStuckFacts?)null);

        await service.ClearAsync(job, CancellationToken.None);

        issues.Open.Keys.Should().ContainSingle().Which.Code.Should().Be("device.report_rejected");
    }

    [Fact]
    public async Task A_completed_collapse_whose_issue_cannot_be_cleared_asks_for_the_follow_ups_which_clear_it()
    {
        var service = Create();
        var job = Job(5);
        await service.RaiseAsync(job, "boom", CancellationToken.None);
        LiveJobs();
        issues.FailNext = true;

        await service.ClearAsync(job, CancellationToken.None);

        await maintenance.Received(1).StartNowAsync(DeviceFollowUpsStep.Name);
        (await service.ReconcileAsync(CancellationToken.None)).Should().Be(1);
        issues.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task A_completed_collapse_whose_issue_is_cleared_asks_for_nothing()
    {
        var service = Create();
        var job = Job(5);
        await service.RaiseAsync(job, "boom", CancellationToken.None);

        await service.ClearAsync(job, CancellationToken.None);

        await maintenance.DidNotReceive().StartNowAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task Follow_ups_that_cannot_be_asked_do_not_fail_the_completed_collapse()
    {
        var service = Create();
        var job = Job(5);
        await service.RaiseAsync(job, "boom", CancellationToken.None);
        maintenance.StartNowAsync(Arg.Any<string>()).ThrowsAsync(new TimeoutException("no answer"));
        issues.FailNext = true;

        var clear = () => service.ClearAsync(job, CancellationToken.None);

        await clear.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Reconciliation_clears_the_issue_of_a_row_that_is_gone_and_keeps_that_of_a_live_row()
    {
        var service = Create();
        var live = Job(5);
        var gone = Job(5);
        await service.RaiseAsync(live, "boom", CancellationToken.None);
        await service.RaiseAsync(gone, "boom", CancellationToken.None);
        LiveJobs(live.Id);

        var cleared = await service.ReconcileAsync(CancellationToken.None);

        cleared.Should().Be(1);
        issues.Open.Keys.Should().ContainSingle().Which.Subject.Should().Be(live.Id.ToString("D"));
    }

    [Fact]
    public async Task Reconciliation_raises_for_a_row_past_the_threshold_that_never_reported_a_failure_and_does_not_repeat_it()
    {
        var service = Create();
        var crashing = Job(6);
        facts.ReadStuckJobsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([crashing]);
        LiveJobs(crashing.Id);

        await service.ReconcileAsync(CancellationToken.None);
        await service.ReconcileAsync(CancellationToken.None);

        issues.Open.Keys.Should().ContainSingle().Which.Subject.Should().Be(crashing.Id.ToString("D"));
        issues.Raises.Should().Be(1);
    }

    [Fact]
    public async Task Reconciliation_goes_on_after_a_failed_write_and_then_fails()
    {
        var service = Create();
        var first = Job(6);
        var second = Job(6);
        facts.ReadStuckJobsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([first, second]);
        LiveJobs(first.Id, second.Id);
        issues.FailNext = true;

        var reconcile = () => service.ReconcileAsync(CancellationToken.None);

        await reconcile.Should().ThrowAsync<AggregateException>();
        issues.Open.Keys.Should().ContainSingle().Which.Subject.Should().Be(second.Id.ToString("D"));
    }

    private sealed class FakeIssues : IPluginIssueRegistryFactory, IOpenAlertReader
    {
        public Dictionary<(Guid Instance, string Code, string? Subject), IssueReport> Open { get; } = [];
        public int Raises { get; private set; }
        public bool FailNext { get; set; }

        public void Add(Guid instance, string code, string subject)
            => Open[(instance, code, subject)] = new IssueReport { Code = code, Severity = IssueSeverity.Error, Message = "other", Subject = subject };

        public IPluginIssueRegistry Create(Guid pluginInstanceId) => new Registry(this, pluginInstanceId);

        public Task<IReadOnlyList<OpenAlertRef>> ListOpenAsync(IReadOnlyCollection<string> kinds, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OpenAlertRef>>(Open.Keys.Select(key => new OpenAlertRef($"{key.Instance}/{key.Code}/{key.Subject}", "plugin.issue",
                new Dictionary<string, string> { ["pluginInstanceId"] = key.Instance.ToString("D"), ["code"] = key.Code, ["subject"] = key.Subject! }, null)).ToList());

        private sealed class Registry(FakeIssues owner, Guid instance) : IPluginIssueRegistry
        {
            public Task RaiseIssueAsync(string code, IssueSeverity severity, string message, string? fixHint = null, string? repairFlowId = null,
                IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken cancellationToken = default)
                => throw new InvalidOperationException("A collapse issue always carries its subject.");

            public Task RaiseIssueAsync(IssueReport report, CancellationToken cancellationToken)
            {
                if (owner.FailNext)
                {
                    owner.FailNext = false;
                    throw new InvalidOperationException("down");
                }
                owner.Raises++;
                owner.Open[(instance, report.Code, report.Subject)] = report;
                return Task.CompletedTask;
            }

            public Task ClearIssueAsync(string code, CancellationToken cancellationToken = default) => ClearIssueAsync(code, null, cancellationToken);

            public Task ClearIssueAsync(string code, string? subject, CancellationToken cancellationToken)
            {
                if (owner.FailNext)
                {
                    owner.FailNext = false;
                    throw new InvalidOperationException("down");
                }
                owner.Open.Remove((instance, code, subject));
                return Task.CompletedTask;
            }
        }
    }
}
