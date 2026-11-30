using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Onboarding;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Onboarding;
using Xunit;

namespace Reeve.Infrastructure.Tests.Onboarding;

public sealed class OnboardingCancelTests
{
    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Instance = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid ForeignInstance = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly DateTimeOffset T0 = new(2026, 7, 25, 12, 0, 0, TimeSpan.Zero);

    private sealed class MutableClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = T0;
    }

    private sealed class NoOpCorrelation : IOnboardingCorrelationService
    {
        public Task CorrelateDeviceAsync(Guid pluginInstanceId, string deviceExternalId, string deviceRef, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task CorrelateCommissionedNodeAsync(Guid pluginInstanceId, string nodeId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private static ReeveDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private static OnboardingSessionStore NewStore(ReeveDbContext db, MutableClock clock) =>
        new(db, clock, Options.Create(new OnboardingSessionOptions { TerminalRetentionMinutes = 60 }));

    private static DeviceOnboardingService NewService(IOnboardingSessionStore store) =>
        new(Substitute.For<IPluginInstanceManager>(),
            store,
            new NoOpCorrelation(),
            Options.Create(new DeviceOnboardingServiceOptions()),
            NullLogger<DeviceOnboardingService>.Instance,
            TimeProvider.System);

    private static OnboardingCaller CallerFor(Guid principal, params Guid[] instances) =>
        new(principal, new HashSet<Guid>(instances));

    private static async Task<OnboardingSession> SeedAsync(
        OnboardingSessionStore store, MutableClock clock, OnboardingSessionStatus status, Guid? instance = null)
    {
        var session = await store.CreateAsync(Owner, "matter", instance ?? Instance, CancellationToken.None);
        clock.UtcNow = clock.UtcNow.AddSeconds(1);

        switch (status)
        {
            case OnboardingSessionStatus.Commissioning:
                await store.BeginCommissioningAsync(session.Id);
                break;
            case OnboardingSessionStatus.Succeeded:
                await store.BeginCommissioningAsync(session.Id);
                await store.RecordCommissionedNodeAsync(session.Id, "0xNODE");
                await store.SucceedAsync(session.Id, "device-1");
                break;
            case OnboardingSessionStatus.Failed:
                await store.FailAsync(session.Id, OnboardingFailureKind.Terminal, "seeded terminal");
                break;
            case OnboardingSessionStatus.Cancelled:
                await store.CancelAsync(session.Id);
                break;
            case OnboardingSessionStatus.Pending:
            default:
                break;
        }

        return session;
    }

    [Fact]
    public async Task Store_cancel_persists_pending_to_cancelled()
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = NewStore(db, clock);
        var session = await SeedAsync(store, clock, OnboardingSessionStatus.Pending);

        clock.UtcNow = T0.AddMinutes(4);
        await store.CancelAsync(session.Id);

        var reloaded = await store.GetAsync(session.Id, Owner);
        reloaded.Should().NotBeNull();
        reloaded!.Status.Should().Be(OnboardingSessionStatus.Cancelled);
        reloaded.CompletedAtUtc.Should().Be(T0.AddMinutes(4), "Cancel reuses CompletedAtUtc — no new column");
        reloaded.FailureKind.Should().Be(OnboardingFailureKind.None);
    }

    [Theory]
    [InlineData(OnboardingSessionStatus.Commissioning)]
    [InlineData(OnboardingSessionStatus.Succeeded)]
    [InlineData(OnboardingSessionStatus.Failed)]
    public async Task Store_cancel_throws_from_any_state_other_than_pending(OnboardingSessionStatus seeded)
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = NewStore(db, clock);
        var session = await SeedAsync(store, clock, seeded);

        var act = () => store.CancelAsync(session.Id);

        await act.Should().ThrowAsync<InvalidOperationException>();
        var reloaded = await store.GetAsync(session.Id, Owner);
        reloaded!.Status.Should().Be(seeded, "the refused cancel must not have been persisted");
    }

    [Fact]
    public async Task Store_purge_retires_cancelled_sessions_like_the_other_terminal_states()
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = NewStore(db, clock);
        var session = await SeedAsync(store, clock, OnboardingSessionStatus.Cancelled);

        clock.UtcNow = T0.AddMinutes(120);
        var purged = await store.PurgeTerminalAsync();

        purged.Should().Be(1);
        (await store.GetForSystemAsync(session.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Store_cancel_removes_the_row_from_the_pending_idle_ttl_sweep()
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = new OnboardingSessionStore(db, clock,
            Options.Create(new OnboardingSessionOptions { PendingIdleTtlMinutes = 10 }));
        var session = await store.CreateAsync(Owner, "matter", Instance, CancellationToken.None);

        await store.CancelAsync(session.Id);
        clock.UtcNow = T0.AddHours(5);
        var swept = await store.ExpireIdlePendingAsync();

        swept.Should().Be(0, "a cancelled session is no longer Pending");
        (await store.GetForSystemAsync(session.Id))!.Status.Should().Be(OnboardingSessionStatus.Cancelled);
    }

    private static readonly string[] MembersPermittedADefaultImplementation = [];

    [Fact]
    public void Store_no_member_carries_an_unjustified_default_implementation()
    {
        var members = typeof(IOnboardingSessionStore).GetMethods();

        members.Select(m => m.Name).Should().Contain(nameof(IOnboardingSessionStore.CancelAsync));

        var defaulted = members.Where(m => !m.IsAbstract).Select(m => m.Name).ToArray();

        defaulted.Should().BeEquivalentTo(MembersPermittedADefaultImplementation,
            "a default interface implementation silently hands every non-overriding implementer (a test double, a "
            + "caching/decorating wrapper, a second store) a fabricated success or a fabricated value; a member may "
            + "only carry one once it is argued for on MembersPermittedADefaultImplementation, which is empty today");
    }

    private sealed class SilentNoOpCancelStore(IOnboardingSessionStore inner) : IOnboardingSessionStore
    {
        public Task CancelAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<OnboardingSession> CreateAsync(Guid principalId, string kind, Guid pluginInstanceId, CancellationToken cancellationToken = default)
            => inner.CreateAsync(principalId, kind, pluginInstanceId, cancellationToken);
        public Task<OnboardingSession?> GetAsync(string sessionId, Guid principalId, CancellationToken cancellationToken = default)
            => inner.GetAsync(sessionId, principalId, cancellationToken);
        public Task<OnboardingSession?> GetForSystemAsync(string sessionId, CancellationToken cancellationToken = default)
            => inner.GetForSystemAsync(sessionId, cancellationToken);
        public Task BeginCommissioningAsync(string sessionId, CancellationToken cancellationToken = default)
            => inner.BeginCommissioningAsync(sessionId, cancellationToken);
        public Task ReopenForRetryAsync(string sessionId, CancellationToken cancellationToken = default)
            => inner.ReopenForRetryAsync(sessionId, cancellationToken);
        public Task TouchAsync(string sessionId, Guid principalId, CancellationToken cancellationToken = default)
            => inner.TouchAsync(sessionId, principalId, cancellationToken);
        public Task RecordCommissionedNodeAsync(string sessionId, string nodeId, CancellationToken cancellationToken = default)
            => inner.RecordCommissionedNodeAsync(sessionId, nodeId, cancellationToken);
        public Task ReclaimForCommissionedNodeAsync(string sessionId, string nodeId, CancellationToken cancellationToken = default)
            => inner.ReclaimForCommissionedNodeAsync(sessionId, nodeId, cancellationToken);
        public Task SucceedAsync(string sessionId, string deviceRef, CancellationToken cancellationToken = default)
            => inner.SucceedAsync(sessionId, deviceRef, cancellationToken);
        public Task<OnboardingSession?> FindCommissionedForDeviceAsync(Guid pluginInstanceId, string deviceExternalId, CancellationToken cancellationToken = default)
            => inner.FindCommissionedForDeviceAsync(pluginInstanceId, deviceExternalId, cancellationToken);
        public Task FailAsync(string sessionId, OnboardingFailureKind kind, string reason, CancellationToken cancellationToken = default)
            => inner.FailAsync(sessionId, kind, reason, cancellationToken);
        public Task<bool> FailIfPendingAsync(string sessionId, OnboardingFailureKind kind, string reason, CancellationToken cancellationToken = default)
            => inner.FailIfPendingAsync(sessionId, kind, reason, cancellationToken);
        public Task EscalateRetryableFailureToTerminalAsync(string sessionId, string reason, CancellationToken cancellationToken = default)
            => inner.EscalateRetryableFailureToTerminalAsync(sessionId, reason, cancellationToken);
        public Task<int> ExpireIdlePendingAsync(CancellationToken cancellationToken = default) => inner.ExpireIdlePendingAsync(cancellationToken);
        public Task<int> TimeOutStuckCommissioningAsync(CancellationToken cancellationToken = default) => inner.TimeOutStuckCommissioningAsync(cancellationToken);
        public Task<int> TimeOutUncorrelatedCommissioningAsync(CancellationToken cancellationToken = default) => inner.TimeOutUncorrelatedCommissioningAsync(cancellationToken);
        public Task<int> PurgeTerminalAsync(CancellationToken cancellationToken = default) => inner.PurgeTerminalAsync(cancellationToken);
    }

    private sealed class PurgedAfterCancelStore(OnboardingSessionStore inner) : IOnboardingSessionStore
    {
        private bool _cancelled;

        public async Task CancelAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            await inner.CancelAsync(sessionId, cancellationToken);
            _cancelled = true;
        }

        public Task<OnboardingSession?> GetAsync(string sessionId, Guid principalId, CancellationToken cancellationToken = default)
            => _cancelled ? Task.FromResult<OnboardingSession?>(null) : inner.GetAsync(sessionId, principalId, cancellationToken);

        public Task<OnboardingSession> CreateAsync(Guid principalId, string kind, Guid pluginInstanceId, CancellationToken cancellationToken = default)
            => inner.CreateAsync(principalId, kind, pluginInstanceId, cancellationToken);
        public Task<OnboardingSession?> GetForSystemAsync(string sessionId, CancellationToken cancellationToken = default)
            => inner.GetForSystemAsync(sessionId, cancellationToken);
        public Task BeginCommissioningAsync(string sessionId, CancellationToken cancellationToken = default)
            => inner.BeginCommissioningAsync(sessionId, cancellationToken);
        public Task ReopenForRetryAsync(string sessionId, CancellationToken cancellationToken = default)
            => inner.ReopenForRetryAsync(sessionId, cancellationToken);
        public Task TouchAsync(string sessionId, Guid principalId, CancellationToken cancellationToken = default)
            => inner.TouchAsync(sessionId, principalId, cancellationToken);
        public Task RecordCommissionedNodeAsync(string sessionId, string nodeId, CancellationToken cancellationToken = default)
            => inner.RecordCommissionedNodeAsync(sessionId, nodeId, cancellationToken);
        public Task ReclaimForCommissionedNodeAsync(string sessionId, string nodeId, CancellationToken cancellationToken = default)
            => inner.ReclaimForCommissionedNodeAsync(sessionId, nodeId, cancellationToken);
        public Task SucceedAsync(string sessionId, string deviceRef, CancellationToken cancellationToken = default)
            => inner.SucceedAsync(sessionId, deviceRef, cancellationToken);
        public Task<OnboardingSession?> FindCommissionedForDeviceAsync(Guid pluginInstanceId, string deviceExternalId, CancellationToken cancellationToken = default)
            => inner.FindCommissionedForDeviceAsync(pluginInstanceId, deviceExternalId, cancellationToken);
        public Task FailAsync(string sessionId, OnboardingFailureKind kind, string reason, CancellationToken cancellationToken = default)
            => inner.FailAsync(sessionId, kind, reason, cancellationToken);
        public Task<bool> FailIfPendingAsync(string sessionId, OnboardingFailureKind kind, string reason, CancellationToken cancellationToken = default)
            => inner.FailIfPendingAsync(sessionId, kind, reason, cancellationToken);
        public Task EscalateRetryableFailureToTerminalAsync(string sessionId, string reason, CancellationToken cancellationToken = default)
            => inner.EscalateRetryableFailureToTerminalAsync(sessionId, reason, cancellationToken);
        public Task<int> ExpireIdlePendingAsync(CancellationToken cancellationToken = default) => inner.ExpireIdlePendingAsync(cancellationToken);
        public Task<int> TimeOutStuckCommissioningAsync(CancellationToken cancellationToken = default) => inner.TimeOutStuckCommissioningAsync(cancellationToken);
        public Task<int> TimeOutUncorrelatedCommissioningAsync(CancellationToken cancellationToken = default) => inner.TimeOutUncorrelatedCommissioningAsync(cancellationToken);
        public Task<int> PurgeTerminalAsync(CancellationToken cancellationToken = default) => inner.PurgeTerminalAsync(cancellationToken);
    }

    [Fact]
    public async Task Service_cancel_refuses_when_the_store_silently_did_not_transition_the_session()
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var real = NewStore(db, clock);
        var session = await SeedAsync(real, clock, OnboardingSessionStatus.Pending);
        var service = NewService(new SilentNoOpCancelStore(real));

        var result = await service.CancelAsync(session.Id, CallerFor(Owner, Instance));

        result.Access.Should().Be(CancelOnboardingAccess.NotCancellable,
            "a cancel that did not actually abort the session must not be reported as a success");
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Pending,
            "the refusal must carry the session's TRUE current state, not an assumed Cancelled");
        (await real.GetForSystemAsync(session.Id))!.Status.Should().Be(OnboardingSessionStatus.Pending);
    }

    [Fact]
    public async Task Service_cancel_still_succeeds_when_the_cancelled_row_is_purged_before_the_re_read()
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var real = NewStore(db, clock);
        var session = await SeedAsync(real, clock, OnboardingSessionStatus.Pending);
        var service = NewService(new PurgedAfterCancelStore(real));

        var result = await service.CancelAsync(session.Id, CallerFor(Owner, Instance));

        result.Access.Should().Be(CancelOnboardingAccess.Cancelled);
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Cancelled,
            "the only snapshot left is the PRE-cancel one (still Pending) — echoing it under a 200/Cancelled would "
            + "make the wizard render 'still searching' for a session that is gone");
        (await real.GetForSystemAsync(session.Id))!.Status.Should().Be(OnboardingSessionStatus.Cancelled,
            "the underlying store really did cancel it");
    }

    [Fact]
    public async Task Service_cancel_moves_a_pending_session_to_cancelled_and_returns_the_persisted_state()
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = NewStore(db, clock);
        var service = NewService(store);
        var session = await SeedAsync(store, clock, OnboardingSessionStatus.Pending);

        var result = await service.CancelAsync(session.Id, CallerFor(Owner, Instance));

        result.Access.Should().Be(CancelOnboardingAccess.Cancelled);
        result.Session.Should().NotBeNull();
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Cancelled);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.None);

        var read = await service.GetSessionAsync(session.Id, CallerFor(Owner, Instance));
        read!.Status.Should().Be(DeviceOnboardingSessionState.Cancelled);
    }

    [Theory]
    [InlineData(OnboardingSessionStatus.Commissioning, DeviceOnboardingSessionState.Commissioning)]
    [InlineData(OnboardingSessionStatus.Succeeded, DeviceOnboardingSessionState.Succeeded)]
    [InlineData(OnboardingSessionStatus.Failed, DeviceOnboardingSessionState.Failed)]
    public async Task Service_cancel_refuses_a_non_pending_session_and_returns_its_current_state(
        OnboardingSessionStatus seeded, DeviceOnboardingSessionState expectedWire)
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = NewStore(db, clock);
        var service = NewService(store);
        var session = await SeedAsync(store, clock, seeded);

        var result = await service.CancelAsync(session.Id, CallerFor(Owner, Instance));

        result.Access.Should().Be(CancelOnboardingAccess.NotCancellable);
        result.Session.Should().NotBeNull("a refusal must tell the client what the session actually is");
        result.Session!.Status.Should().Be(expectedWire);

        (await store.GetForSystemAsync(session.Id))!.Status.Should().Be(seeded, "the refusal must not mutate the row");
    }

    [Fact]
    public async Task Service_cancel_leaves_a_commissioning_session_in_the_correlation_candidate_set()
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = NewStore(db, clock);
        var service = NewService(store);
        var session = await store.CreateAsync(Owner, "matter", Instance, CancellationToken.None);
        await store.BeginCommissioningAsync(session.Id);
        await store.RecordCommissionedNodeAsync(session.Id, "0x1122334455667788");

        var result = await service.CancelAsync(session.Id, CallerFor(Owner, Instance));

        result.Access.Should().Be(CancelOnboardingAccess.NotCancellable);
        var candidate = await store.FindCommissionedForDeviceAsync(Instance, "0x1122334455667788");
        candidate.Should().NotBeNull("the refused cancel must leave the session correlatable");
        candidate!.Id.Should().Be(session.Id);
    }

    [Fact]
    public async Task Service_cancel_is_a_not_found_for_a_different_principal()
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = NewStore(db, clock);
        var service = NewService(store);
        var session = await SeedAsync(store, clock, OnboardingSessionStatus.Pending);

        var result = await service.CancelAsync(session.Id, CallerFor(Other, Instance));

        result.Access.Should().Be(CancelOnboardingAccess.NotFound);
        result.Session.Should().BeNull();
        (await store.GetForSystemAsync(session.Id))!.Status.Should().Be(OnboardingSessionStatus.Pending,
            "a foreign caller must not be able to terminate someone else's session");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("does-not-exist")]
    public async Task Service_cancel_is_a_not_found_for_a_missing_or_blank_id(string sessionId)
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = NewStore(db, clock);
        var service = NewService(store);

        var result = await service.CancelAsync(sessionId, CallerFor(Owner, Instance));

        result.Access.Should().Be(CancelOnboardingAccess.NotFound);
    }

    [Fact]
    public async Task Service_cancel_is_forbidden_when_the_caller_lost_authorization_for_the_target_instance()
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = NewStore(db, clock);
        var service = NewService(store);
        var session = await SeedAsync(store, clock, OnboardingSessionStatus.Pending);

        var result = await service.CancelAsync(session.Id, CallerFor(Owner, ForeignInstance));

        result.Access.Should().Be(CancelOnboardingAccess.Forbidden);
        result.Session.Should().BeNull();
        (await store.GetForSystemAsync(session.Id))!.Status.Should().Be(OnboardingSessionStatus.Pending);
    }

    [Fact]
    public async Task Service_cancel_twice_refuses_the_second_call_rather_than_throwing()
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = NewStore(db, clock);
        var service = NewService(store);
        var session = await SeedAsync(store, clock, OnboardingSessionStatus.Pending);
        var caller = CallerFor(Owner, Instance);

        (await service.CancelAsync(session.Id, caller)).Access.Should().Be(CancelOnboardingAccess.Cancelled);
        var second = await service.CancelAsync(session.Id, caller);

        second.Access.Should().Be(CancelOnboardingAccess.NotCancellable);
        second.Session!.Status.Should().Be(DeviceOnboardingSessionState.Cancelled);
    }

    [Fact]
    public async Task Complete_after_a_cancel_is_a_no_op_returning_the_cancelled_state()
    {
        var clock = new MutableClock();
        await using var db = NewDb();
        var store = NewStore(db, clock);
        var service = NewService(store);
        var session = await SeedAsync(store, clock, OnboardingSessionStatus.Pending);
        var caller = CallerFor(Owner, Instance);
        await service.CancelAsync(session.Id, caller);

        var completed = await service.CompleteAsync(caller, new CompleteDeviceOnboardingRequest(
            session.Id,
            new DeviceOnboardingNetworkLocationDto("192.168.1.50", 5540),
            "20202021",
            new DeviceOnboardingDeviceDescriptorDto(0x1234, 0x5678, 10)));

        completed.Access.Should().Be(CompleteOnboardingAccess.Ok);
        completed.Session!.Status.Should().Be(DeviceOnboardingSessionState.Cancelled,
            "a cancelled session is terminal — complete returns it unchanged");
    }

    [Fact]
    public void Cancelled_serializes_as_the_string_Cancelled_never_an_ordinal()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var dto = new DeviceOnboardingSessionDto(
            "sess-1", "matter", Instance, DeviceOnboardingSessionState.Cancelled, null,
            DeviceOnboardingFailureReasonKind.None, null, null);

        var json = JsonSerializer.Serialize(dto, options);

        json.Should().Contain("\"status\":\"Cancelled\"");
        json.Should().NotContain("\"status\":4", "the session state is a wire STRING, not an ordinal");
        json.Should().NotMatchRegex("\"status\":\\d");

        var roundTripped = JsonSerializer.Deserialize<DeviceOnboardingSessionDto>(json, options);
        roundTripped!.Status.Should().Be(DeviceOnboardingSessionState.Cancelled);
    }

    [Fact]
    public void Wire_session_state_appends_cancelled_last_keeping_succeeded_2_and_failed_3()
    {
        ((int)DeviceOnboardingSessionState.Succeeded).Should().Be(2);
        ((int)DeviceOnboardingSessionState.Failed).Should().Be(3);
        ((int)DeviceOnboardingSessionState.Cancelled).Should().Be(4,
            "IosServerContractUnchangedTests' \"status\":2 / \"status\":3 guards are vacuous if the enum is reordered");
    }

    private static readonly string[] ReadSideOnlyWireSessionStates =
    [
        nameof(DeviceOnboardingSessionState.Unknown),
    ];

    [Fact]
    public void Domain_and_wire_session_states_stay_name_aligned()
    {
        var domain = Enum.GetNames<OnboardingSessionStatus>();
        var wire = Enum.GetNames<DeviceOnboardingSessionState>();

        domain.Should().BeSubsetOf(wire, "every domain status needs a wire counterpart with the same name");

        wire.Except(domain).Should().BeEquivalentTo(ReadSideOnlyWireSessionStates,
            "a wire state with no domain counterpart is legitimate ONLY as a client-side decode sentinel");
    }
}
