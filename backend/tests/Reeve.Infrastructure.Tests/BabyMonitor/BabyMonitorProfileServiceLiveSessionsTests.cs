using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.BabyMonitor;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorProfileServiceLiveSessionsTests
{
    private static readonly Guid Manager = Guid.NewGuid();
    private static readonly Guid Profile = Guid.NewGuid();

    private static BabyMonitorSessionRecord Record(Guid userId, string installation, Guid? sessionId = null)
        => new(sessionId ?? Guid.NewGuid(), userId, installation);

    [Fact]
    public async Task Only_live_sessions_are_read()
    {
        var store = new FakeSessionStore();
        var live = Record(Guid.NewGuid(), "phone-aaaa1111");
        store.Live.Add(live);
        store.Lapsed.Add(Record(Guid.NewGuid(), "phone-bbbb2222"));

        var result = await BabyMonitorProfileService.ReadLiveAsync(store, Profile, CancellationToken.None);

        result.Should().ContainSingle().Which.SessionId.Should().Be(live.SessionId);
    }

    [Fact]
    public void Display_names_are_resolved_and_the_list_is_ordered_by_name_then_tag()
    {
        var alex = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var live = new[] { Record(bob, "install-0002"), Record(alex, "install-9999"), Record(alex, "install-1111") };
        var names = new Dictionary<Guid, string> { [alex] = "Alex", [bob] = "Bob" };

        var result = BabyMonitorProfileService.ToLiveSessionResponses(live, names);

        result.Select(item => (item.UserDisplayName, item.DeviceTag)).Should().Equal(("Alex", "1111"), ("Alex", "9999"), ("Bob", "0002"));
    }

    [Fact]
    public void A_user_who_cannot_be_resolved_is_listed_as_unknown_rather_than_dropped()
    {
        var result = BabyMonitorProfileService.ToLiveSessionResponses([Record(Guid.NewGuid(), "install-0002")], new Dictionary<Guid, string>());

        result.Should().ContainSingle().Which.UserDisplayName.Should().Be("Unknown user");
    }

    [Theory]
    [InlineData("abcdefgh", "efgh")]
    [InlineData("abcd", "abcd")]
    [InlineData("ab", "ab")]
    public void The_device_tag_is_at_most_the_last_four_characters_of_the_installation_id(string installation, string expected)
    {
        var user = Guid.NewGuid();

        var result = BabyMonitorProfileService.ToLiveSessionResponses([Record(user, installation)], new Dictionary<Guid, string> { [user] = "Alex" });

        result.Single().DeviceTag.Should().Be(expected);
    }

    [Fact]
    public async Task A_caller_without_the_manage_permission_is_refused_and_the_store_is_not_read()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.EnsurePermissionAsync(Manager, PermissionCodes.BabyMonitorManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException()));
        var store = new FakeSessionStore();

        using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused").Options);
        var service = new BabyMonitorProfileService(db, authorization, Substitute.For<ICurrentUserAccessor>(), Substitute.For<ISystemClock>(),
            Substitute.For<IDeviceModelRevalidator>(), Substitute.For<IDeviceModelFindingQuery>(), Options.Create(new BabyMonitorOptions { Enabled = true }), store);

        var act = () => service.ListLiveSessionsAsync(Manager, Profile);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        store.ListCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(typeof(RedisConnectionException))]
    [InlineData(typeof(RedisTimeoutException))]
    public async Task A_redis_failure_becomes_unavailable(Type failure)
    {
        var store = new FakeSessionStore
        {
            Failure = failure == typeof(RedisTimeoutException)
                ? new RedisTimeoutException(CommandFlags.None, "slow", CommandStatus.Unknown)
                : new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "down", null, CommandStatus.Unknown),
        };

        var act = () => BabyMonitorProfileService.ReadLiveAsync(store, Profile, CancellationToken.None);

        await act.Should().ThrowAsync<BabyMonitorUnavailableException>();
    }

    private sealed class FakeSessionStore : IBabyMonitorSessionStore
    {
        public List<BabyMonitorSessionRecord> Live { get; } = [];
        public List<BabyMonitorSessionRecord> Lapsed { get; } = [];
        public Exception? Failure { get; set; }
        public int ListCalls { get; private set; }

        public Task<BabyMonitorSessionList> ListAsync(Guid profileId, CancellationToken cancellationToken)
        {
            ListCalls++;
            return Failure is { } failure ? Task.FromException<BabyMonitorSessionList>(failure) : Task.FromResult(new BabyMonitorSessionList(Live.ToList(), Lapsed.ToList()));
        }

        public Task<Guid> CreateAsync(Guid profileId, Guid userId, string installationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BabyMonitorSessionRecord?> GetAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> TryRenewAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
