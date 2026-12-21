using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;

namespace Reeve.Infrastructure.Tests.Cluster.ReplicaStatus;

public sealed class ReplicaRosterReaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    private readonly IReplicaBootStateStore bootState = Substitute.For<IReplicaBootStateStore>();
    private readonly IClusterStatus status = Substitute.For<IClusterStatus>();
    private readonly FakeTimeProvider time = new(Now);

    private ReplicaRosterReader Reader()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new ReplicaRosterReader(bootState, status, time, new RecoveryReplicaIdentity("reeve-0"),
            Options.Create(new CoordinationOptions()), clock, NullLogger<ReplicaRosterReader>.Instance);
    }

    private void Rows(params ReplicaBootStateRow[] rows) =>
        bootState.ReadAllAsync(default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>(rows));

    private void Members(params ClusterMemberStatus[] members) =>
        status.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(new ClusterStatusRead { ReadAt = Now, Members = members }));

    private static ReplicaBootStateRow Old(string id) => new(id, 0, Now.AddDays(-99), null, null);

    private static ClusterStatusSection Reeve(TimeSpan age, bool safeMode = false, string? reason = null) => new()
    {
        Name = ReeveStatusSection.SectionName,
        Age = age,
        Values = JsonSerializer.SerializeToElement(new ReeveStatusValues
        {
            ProcessId = Guid.NewGuid(),
            ProcessStartedAtUtc = Now.AddHours(-1),
            SafeMode = safeMode,
            SafeModeReason = reason,
            PluginFaultsKnown = true,
            FaultedPlugins = [],
            PluginsWaitingForSecret = [],
            SecretProvidersKnown = true,
            SecretProviders = [],
            UnresolvedSecretReferences = 0,
            HeldUnitKinds = ["helper-time-tick"],
        }.ToSectionValues()),
    };

    private static ClusterMemberStatus Member(string id, string state = "active", bool leaseValid = true, params ClusterStatusSection[] sections) => new()
    {
        ReplicaId = id,
        Epoch = 1,
        State = state,
        LeaseExpiresAt = Now.AddSeconds(leaseValid ? 20 : -5),
        LeaseValid = leaseValid,
        AppliedSeq = 0,
        ServingSince = Now.AddHours(-1),
        Version = "7.5.0+abc",
        Protocol = 1,
        Sections = sections,
        Fences = [],
    };

    private static ClusterMemberStatus Fenced(string id, TimeSpan leaseEndedAgo) =>
        Member(id, "fenced", false) with { LeaseExpiresAt = Now - leaseEndedAgo };

    private static ReplicaBootStateRow SeenMinutesAgo(string id, int minutes) =>
        new(id, 0, Now.AddDays(-99), null, null, Now.AddMinutes(-minutes));

    private static ClusterMemberStatus Drained(string id, TimeSpan leaseEndedAgo) =>
        Member(id, "draining", false) with { LeaseExpiresAt = Now - leaseEndedAgo };

    private static ReplicaBootStateRow Reporting(string id) => new(id, 0, Now.AddMinutes(-5), null, null, Now);

    [Fact]
    public async Task A_replica_that_drained_within_the_grace_is_still_expected_and_silent_so_nothing_clears()
    {
        Rows(Reporting("reeve-0"), SeenMinutesAgo("reeve-old", 3));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.FromSeconds(5))), Drained("reeve-old", TimeSpan.FromMinutes(4)));

        var roster = await Reader().ReadAsync();

        roster.IsExpected("reeve-old").Should().BeTrue();
        roster.Silent.Should().Equal("reeve-old");
    }

    [Fact]
    public async Task A_replica_that_drained_with_its_lease_still_valid_is_still_expected()
    {
        Rows(Reporting("reeve-0"), SeenMinutesAgo("reeve-old", 3));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.FromSeconds(5))), Member("reeve-old", "draining", leaseValid: true));

        var roster = await Reader().ReadAsync();

        roster.Silent.Should().Equal("reeve-old");
    }

    [Fact]
    public async Task A_replica_that_drained_exactly_at_the_grace_is_still_expected()
    {
        Rows(Reporting("reeve-0"), SeenMinutesAgo("reeve-old", 3));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.FromSeconds(5))), Drained("reeve-old", ReplicaRunning.DepartureGrace));

        var roster = await Reader().ReadAsync();

        roster.IsExpected("reeve-old").Should().BeTrue();
        roster.Silent.Should().Equal("reeve-old");
    }

    [Fact]
    public async Task The_grace_is_measured_on_the_database_clock_of_the_read_not_the_local_clock()
    {
        Rows(Reporting("reeve-0"), SeenMinutesAgo("reeve-old", 3));
        var drained = Drained("reeve-old", TimeSpan.FromMinutes(1));
        status.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(new ClusterStatusRead
        {
            ReadAt = Now.AddMinutes(10),
            Members = [Member("reeve-0", sections: Reeve(TimeSpan.FromSeconds(5))), drained],
        }));

        var roster = await Reader().ReadAsync();

        roster.IsExpected("reeve-old").Should().BeFalse();
        roster.History.Should().Contain("reeve-old");
    }

    [Fact]
    public async Task A_replica_that_drained_past_the_grace_is_history()
    {
        Rows(Reporting("reeve-0"), SeenMinutesAgo("reeve-old", 3));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.FromSeconds(5))), Drained("reeve-old", TimeSpan.FromMinutes(6)));

        var roster = await Reader().ReadAsync();

        roster.IsExpected("reeve-old").Should().BeFalse();
        roster.History.Should().Contain("reeve-old");
        roster.Silent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_whose_own_row_reads_draining_under_the_same_id_is_expected()
    {
        Rows(Reporting("reeve-0"));
        Members(Drained("reeve-0", TimeSpan.FromMinutes(30)));

        var roster = await Reader().ReadAsync();

        roster.IsExpected("reeve-0").Should().BeTrue();
    }

    [Fact]
    public async Task A_replica_that_crashed_with_an_expired_lease_is_still_missing()
    {
        Rows(Reporting("reeve-0"), SeenMinutesAgo("reeve-old", 3));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.FromSeconds(5))), Member("reeve-old", "active", leaseValid: false));

        var roster = await Reader().ReadAsync();

        roster.IsExpected("reeve-old").Should().BeTrue();
        roster.Silent.Should().Equal("reeve-old");
    }

    [Fact]
    public async Task A_fenced_replica_stays_missing_however_long_its_lease_has_ended()
    {
        Rows(Reporting("reeve-0"), SeenMinutesAgo("reeve-old", 3));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.FromSeconds(5))), Fenced("reeve-old", TimeSpan.FromMinutes(30)));

        var roster = await Reader().ReadAsync();

        roster.IsExpected("reeve-old").Should().BeTrue();
        roster.Silent.Should().Equal("reeve-old");
    }

    [Fact]
    public async Task An_old_fenced_row_is_running_and_a_member_but_does_not_agree()
    {
        Rows(Old("reeve-0"));
        Members(Member("reeve-0"), Fenced("ghost", TimeSpan.FromHours(2)));

        var roster = await Reader().ReadAsync();

        roster.Running.Should().BeEquivalentTo(["reeve-0", "ghost"]);
        roster.Members.Select(member => member.ReplicaId).Should().BeEquivalentTo(["reeve-0", "ghost"]);
        roster.Agreeing.Should().BeEquivalentTo(["reeve-0"]);
    }

    [Fact]
    public async Task A_fenced_row_within_the_grace_is_running_and_agrees()
    {
        Rows(Old("reeve-0"));
        Members(Member("reeve-0"), Fenced("ghost", TimeSpan.FromMinutes(4)));

        var roster = await Reader().ReadAsync();

        roster.Running.Should().BeEquivalentTo(["reeve-0", "ghost"]);
        roster.Agreeing.Should().BeEquivalentTo(["reeve-0", "ghost"]);
    }

    [Fact]
    public async Task A_returning_id_with_a_valid_lease_agrees()
    {
        Rows(Old("reeve-0"));
        Members(Member("reeve-0"), Member("ghost", "joining") with { Epoch = 2 });

        var roster = await Reader().ReadAsync();

        roster.Agreeing.Should().BeEquivalentTo(["reeve-0", "ghost"]);
    }

    [Fact]
    public async Task A_running_member_under_a_boot_row_id_is_expected_and_its_fresh_section_is_its_report()
    {
        Rows(Old("reeve-0"), Old("reeve-1"), Old("reeve-dead"));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.FromSeconds(2))), Member("reeve-1", sections: Reeve(TimeSpan.FromSeconds(2), safeMode: true, reason: "boot loop")));

        var roster = await Reader().ReadAsync();

        roster.Expected.Should().BeEquivalentTo("reeve-0", "reeve-1");
        roster.History.Should().Equal("reeve-dead");
        roster.Silent.Should().BeEmpty();
        var report = roster.Reports["reeve-1"];
        report.SafeMode.Should().BeTrue();
        report.SafeModeReason.Should().Be("boot loop");
        report.BuildVersion.Should().Be("7.5.0+abc");
        report.ReportedAtUtc.Should().Be(Now.AddSeconds(-2));
        report.HeldUnitKinds.Should().Equal("helper-time-tick");
        report.ProcessId.Should().NotBeNull();
    }

    [Fact]
    public async Task A_running_member_is_expected_even_without_a_boot_row()
    {
        Rows(Old("reeve-0"));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.Zero)), Member("reeve-3", sections: Reeve(TimeSpan.Zero)));

        var roster = await Reader().ReadAsync();

        roster.Expected.Should().BeEquivalentTo("reeve-0", "reeve-3");
    }

    [Fact]
    public async Task A_section_older_than_forty_five_seconds_is_no_report_and_the_running_member_reads_silent()
    {
        Rows(Old("reeve-0"), Old("reeve-1"));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.Zero)), Member("reeve-1", sections: Reeve(TimeSpan.FromSeconds(46))));

        var roster = await Reader().ReadAsync();

        roster.Silent.Should().Equal("reeve-1");
        roster.Reports.Keys.Should().BeEquivalentTo("reeve-0");
    }

    [Fact]
    public async Task A_section_of_exactly_forty_five_seconds_is_still_a_report()
    {
        Rows(Old("reeve-0"));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.FromSeconds(45))));

        var roster = await Reader().ReadAsync();

        roster.Silent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_member_with_no_reeve_section_reads_silent()
    {
        Rows(Old("reeve-0"), Old("reeve-1"));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.Zero)), Member("reeve-1"));

        var roster = await Reader().ReadAsync();

        roster.Silent.Should().Equal("reeve-1");
    }

    [Fact]
    public async Task A_section_the_reader_cannot_parse_is_no_report()
    {
        Rows(Old("reeve-0"));
        var broken = new ClusterStatusSection { Name = "reeve", Age = TimeSpan.Zero, Values = JsonSerializer.SerializeToElement(new { safeMode = "yes" }) };
        Members(Member("reeve-0", sections: broken));

        var roster = await Reader().ReadAsync();

        roster.Silent.Should().Equal("reeve-0");
    }

    [Fact]
    public async Task A_fenced_member_is_running_and_keeps_its_last_section_readable()
    {
        Rows(Old("reeve-0"), Old("reeve-1"));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.Zero)), Member("reeve-1", "fenced", leaseValid: false, Reeve(TimeSpan.FromSeconds(20), safeMode: true)));

        var roster = await Reader().ReadAsync();

        roster.Running.Should().Contain("reeve-1");
        roster.Reports["reeve-1"].SafeMode.Should().BeTrue();
        roster.Silent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stopped_member_is_not_running_and_a_replica_with_a_lease_past_its_end_neither()
    {
        Rows(Old("reeve-0"), Old("reeve-1"), Old("reeve-2"));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.Zero)), Member("reeve-1", "draining", leaseValid: false), Member("reeve-2", leaseValid: false));

        var roster = await Reader().ReadAsync();

        roster.Running.Should().BeEquivalentTo("reeve-0");
        roster.History.Should().BeEquivalentTo("reeve-1", "reeve-2");
        roster.Members.Select(member => member.ReplicaId).Should().Equal("reeve-0");
    }

    [Fact]
    public async Task A_member_with_no_boot_row_that_is_not_running_is_not_listed()
    {
        Rows(Old("reeve-0"));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.Zero)), Member("removed-pod", "draining", leaseValid: false, Reeve(TimeSpan.FromSeconds(5))));

        var roster = await Reader().ReadAsync();

        roster.Candidates.Should().BeEquivalentTo("reeve-0");
        roster.Reports.Keys.Should().BeEquivalentTo("reeve-0");
    }

    [Fact]
    public async Task A_status_the_database_cannot_answer_fails_the_read()
    {
        Rows(Old("reeve-0"));
        status.ReadAsync(default).ReturnsForAnyArgs(Task.FromException<ClusterStatusRead>(new InvalidOperationException("database down")));

        var read = async () => await Reader().ReadAsync();

        await read.Should().ThrowAsync<InvalidOperationException>();
    }

    private static ReplicaBootStateRow Refused(string id, TimeSpan ago, DateTimeOffset? bootedAt = null) =>
        new(id, 0, bootedAt, Now - ago, BootRefusal.ReasonPrefix + "another build holds a lease", Now - ago);

    [Fact]
    public async Task A_row_whose_latest_record_is_a_refusal_exposes_the_reason_without_the_prefix_and_how_recent_it_is()
    {
        Rows(Old("reeve-0"), Refused("reeve-1", TimeSpan.FromMinutes(1)), Refused("reeve-2", TimeSpan.FromHours(2)));
        Members(Member("reeve-0", sections: Reeve(TimeSpan.Zero)));

        var roster = await Reader().ReadAsync();

        roster.RefusalOf("reeve-1").Should().BeEquivalentTo(new ReplicaRefusal("reeve-1", "another build holds a lease", Now.AddMinutes(-1), true));
        roster.RefusalOf("reeve-2")!.Recent.Should().BeFalse();
        roster.RefusalOf("reeve-0").Should().BeNull();
        roster.Expected.Should().Contain("reeve-1", "its boot attempt stamped it live, so it is expected and silent");
    }

    [Fact]
    public async Task A_refusal_ends_when_the_replica_boots_after_it_or_a_later_failure_replaces_the_reason()
    {
        var booted = Refused("reeve-1", TimeSpan.FromMinutes(5), bootedAt: Now.AddMinutes(-1));
        var failed = Refused("reeve-2", TimeSpan.FromMinutes(5)) with { ConsecutiveFailures = 1, LastFailureReason = "InvalidOperationException: database unavailable" };
        Rows(Old("reeve-0"), booted, failed);
        Members(Member("reeve-0", sections: Reeve(TimeSpan.Zero)));

        var roster = await Reader().ReadAsync();

        roster.Refusals.Should().BeEmpty();
    }
}
