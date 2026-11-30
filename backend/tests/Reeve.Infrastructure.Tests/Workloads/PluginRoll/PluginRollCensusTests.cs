using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class PluginRollCensusTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly IClusterStatus status = Substitute.For<IClusterStatus>();
    private readonly ReplicaProcessIdentity process;

    public PluginRollCensusTests()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("reeve-0");
        process = new ReplicaProcessIdentity(identity);
    }

    private Guid Self => process.Local.ProcessId;

    private PluginRollCensus Census(bool clustered = true) => new(status, process,
        new OwnershipCoordinationMode(Options.Create(new CoordinationOptions { Clustered = clustered })), new FakeTimeProvider(Now));

    private void Members(params ClusterMemberStatus[] members) =>
        status.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(new ClusterStatusRead { ReadAt = Now, Members = members }));

    private static ClusterStatusSection Reeve(Guid processId, double ageSeconds = 1) => new()
    {
        Name = ReeveStatusSection.SectionName,
        Age = TimeSpan.FromSeconds(ageSeconds),
        Values = JsonSerializer.SerializeToElement(new ReeveStatusValues
        {
            ProcessId = processId,
            ProcessStartedAtUtc = Now.AddHours(-1),
            SafeMode = false,
            PluginFaultsKnown = true,
            FaultedPlugins = [],
            PluginsWaitingForSecret = [],
            SecretProvidersKnown = true,
            SecretProviders = [],
            HeldUnitKinds = [],
        }.ToSectionValues()),
    };

    private static ClusterMemberStatus Member(
        string id, long epoch = 1, string state = "active", bool leaseValid = true, params ClusterStatusSection[] sections) => new()
    {
        ReplicaId = id,
        Epoch = epoch,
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

    [Fact]
    public async Task An_unclustered_census_is_this_process_without_reading_the_members()
    {
        var census = await Census(clustered: false).ReadAsync();

        census.Should().Equal(new RollCensusMember("reeve-0", Self));
        await status.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task A_single_member_census_is_this_process_whatever_its_own_section_says()
    {
        Members(Member("reeve-0", sections: Reeve(Guid.NewGuid(), ageSeconds: 600)));

        var census = await Census().ReadAsync();

        census.Should().Equal(new RollCensusMember("reeve-0", Self));
    }

    [Fact]
    public async Task A_peer_enters_the_census_with_the_process_id_of_its_reeve_section()
    {
        var peer = Guid.NewGuid();
        Members(Member("reeve-1", sections: Reeve(peer)), Member("reeve-0"));

        var census = await Census().ReadAsync();

        census.Should().Equal(new RollCensusMember("reeve-1", peer), new RollCensusMember("reeve-0", Self));
    }

    [Fact]
    public async Task A_peer_restarted_as_a_new_process_changes_its_census_entry()
    {
        var before = Guid.NewGuid();
        var after = Guid.NewGuid();
        Members(Member("reeve-0"), Member("reeve-1", epoch: 4, sections: Reeve(before)));
        var first = await Census().ReadAsync();

        Members(Member("reeve-0"), Member("reeve-1", epoch: 5, sections: Reeve(after)));
        var second = await Census().ReadAsync();

        first.Should().ContainSingle(member => member.ReplicaId == "reeve-1").Which.Incarnation.Should().Be(before);
        second.Should().ContainSingle(member => member.ReplicaId == "reeve-1").Which.Incarnation.Should().Be(after);
    }

    [Fact]
    public async Task A_peer_fenced_and_rejoined_in_process_keeps_its_census_entry()
    {
        var peer = Guid.NewGuid();
        Members(Member("reeve-0"), Member("reeve-1", epoch: 4, sections: Reeve(peer)));
        var first = await Census().ReadAsync();

        Members(Member("reeve-0"), Member("reeve-1", epoch: 9, sections: Reeve(peer)));
        var second = await Census().ReadAsync();

        second.Should().Equal(first);
    }

    [Fact]
    public async Task A_peer_without_a_reeve_section_makes_the_census_incomplete()
    {
        Members(Member("reeve-0"), Member("reeve-1"));

        var read = () => Census().ReadAsync();

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reeve-1*incomplete*");
    }

    [Fact]
    public async Task A_peer_whose_section_is_older_than_the_report_bound_makes_the_census_incomplete()
    {
        Members(Member("reeve-0"), Member("reeve-1", sections: Reeve(Guid.NewGuid(), ageSeconds: 46)));

        var read = () => Census().ReadAsync();

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reeve-1*incomplete*");
    }

    [Fact]
    public async Task A_peer_section_at_the_report_bound_still_counts()
    {
        var peer = Guid.NewGuid();
        Members(Member("reeve-0"), Member("reeve-1", sections: Reeve(peer, ageSeconds: 45)));

        var census = await Census().ReadAsync();

        census.Should().Contain(new RollCensusMember("reeve-1", peer));
    }

    [Fact]
    public async Task A_peer_with_an_unreadable_section_makes_the_census_incomplete()
    {
        var unreadable = new ClusterStatusSection
        {
            Name = ReeveStatusSection.SectionName,
            Age = TimeSpan.FromSeconds(1),
            Values = JsonSerializer.SerializeToElement(new { something = "else" }),
        };
        Members(Member("reeve-0"), Member("reeve-1", sections: unreadable));

        var read = () => Census().ReadAsync();

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reeve-1*incomplete*");
    }

    [Fact]
    public async Task Another_section_name_is_not_the_reeve_section()
    {
        var foreign = Reeve(Guid.NewGuid()) with { Name = "owned" };
        Members(Member("reeve-0"), Member("reeve-1", sections: foreign));

        var read = () => Census().ReadAsync();

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reeve-1*incomplete*");
    }

    [Theory]
    [InlineData("fenced", true)]
    [InlineData("draining", true)]
    [InlineData("active", false)]
    [InlineData("joining", false)]
    public async Task A_fenced_draining_or_expired_peer_is_not_in_the_census(string state, bool leaseValid)
    {
        Members(Member("reeve-0"), Member("reeve-1", state: state, leaseValid: leaseValid));

        var census = await Census().ReadAsync();

        census.Should().Equal(new RollCensusMember("reeve-0", Self));
    }

    [Theory]
    [InlineData("joining")]
    [InlineData("rebalancing")]
    public async Task A_leased_joining_or_unknown_state_peer_counts_and_needs_its_section(string state)
    {
        Members(Member("reeve-0"), Member("reeve-1", state: state));

        var read = () => Census().ReadAsync();

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reeve-1*incomplete*");
    }

    [Theory]
    [InlineData("active", false)]
    [InlineData("fenced", true)]
    [InlineData("draining", true)]
    public async Task Members_that_do_not_count_this_replica_make_the_census_incomplete(string state, bool leaseValid)
    {
        Members(Member("reeve-0", state: state, leaseValid: leaseValid), Member("reeve-1", sections: Reeve(Guid.NewGuid())));

        var read = () => Census().ReadAsync();

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*incomplete*");
    }

    [Fact]
    public async Task Members_without_this_replica_make_the_census_incomplete()
    {
        Members(Member("reeve-stale-predecessor", sections: Reeve(Guid.NewGuid())));

        var read = () => Census().ReadAsync();

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*incomplete*");
    }

    [Fact]
    public async Task A_member_read_fault_throws()
    {
        status.ReadAsync(default).ThrowsAsyncForAnyArgs(new InvalidOperationException("members unreachable"));

        var read = () => Census().ReadAsync();

        await read.Should().ThrowAsync<InvalidOperationException>();
    }
}
