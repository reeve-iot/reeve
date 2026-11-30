using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Onboarding;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Persistence;
using Reeve.PluginAbstractions.Onboarding;
using Xunit;

namespace Reeve.Infrastructure.Tests.Onboarding;

public sealed class OnboardingSessionStoreLifecycleTests
{
    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid PluginInstance = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset T0 = new(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);

    private sealed class MutableClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }

    private static readonly OnboardingSessionOptions DefaultOptions = new()
    {
        PendingIdleTtlMinutes = 60,
        AdapterTimeoutMinutes = 5,
        CommissioningHardDeadlineMinutes = 30,
        CorrelationWaitMinutes = 5,
        TerminalRetentionMinutes = 60
    };

    private static ReeveDbContext NewDb(string name, FaultingSaveInterceptor? faults = null)
    {
        var builder = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(name)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning));
        if (faults is not null)
        {
            builder.AddInterceptors(faults);
        }

        return new ReeveDbContext(builder.Options);
    }

    private static OnboardingSessionStore NewStore(ReeveDbContext db, MutableClock clock, OnboardingSessionOptions? options = null) =>
        new(db, clock, Options.Create(options ?? DefaultOptions));

    private static byte[] DecodeSessionId(string id)
    {
        var b64 = id.Replace('-', '+').Replace('_', '/');
        b64 = (b64.Length % 4) switch
        {
            2 => b64 + "==",
            3 => b64 + "=",
            _ => b64
        };
        return Convert.FromBase64String(b64);
    }

    [Fact]
    public async Task Create_mints_a_128bit_plus_csprng_id_bound_to_the_owner()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);

        var a = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);
        var b = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);

        DecodeSessionId(a.Id).Length.Should().BeGreaterThanOrEqualTo(16, "the id must be at least 128-bit CSPRNG");
        a.Id.Should().NotContain("+").And.NotContain("/").And.NotContain("=", "the id must be URL-safe base64");
        a.Id.Should().NotBe(b.Id, "each session must get a fresh unguessable id");
        a.PrincipalId.Should().Be(Owner);
        a.PluginInstanceId.Should().Be(PluginInstance);
        a.Status.Should().Be(OnboardingSessionStatus.Pending);
    }

    [Fact]
    public async Task Get_refuses_a_cross_principal_read_but_serves_the_owner()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var created = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);

        (await store.GetAsync(created.Id, Owner, CancellationToken.None)).Should().NotBeNull();
        (await store.GetAsync(created.Id, Other, CancellationToken.None))
            .Should().BeNull("a session must never be readable by a principal that does not own it");
    }

    [Fact]
    public async Task Create_persists_no_credential_at_all_neither_a_passcode_nor_a_thread_network_key()
    {
        const string secretPasscode = "SECRET-PASSCODE-20250715";
        const string secretNetworkKey = "0e08SECRETTHREADNETWORKKEY";

        _ = new OnboardingResult(new NetworkLocation("10.0.0.5", 5540), secretPasscode, new DeviceDescriptor(1, 2, 3));
        _ = new OnboardingContext { Thread = new ThreadOperationalDataset(secretNetworkKey, "aabbccdd") };

        var clock = new MutableClock { UtcNow = T0 };
        var dbName = Guid.NewGuid().ToString();
        string id;

        await using (var db = NewDb(dbName))
        {
            var store = NewStore(db, clock);
            var created = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);
            id = created.Id;
            created.ToString().Should().NotContain(secretPasscode).And.NotContain(secretNetworkKey);
        }

        await using (var db2 = NewDb(dbName))
        {
            var reread = await db2.OnboardingSessions.SingleAsync();
            reread.Id.Should().Be(id);

            var persisted = db2.Entry(reread).Properties
                .Select(property => property.CurrentValue?.ToString() ?? string.Empty)
                .ToArray();

            persisted.Should().NotBeEmpty("the sweep is only meaningful if it actually read the row's columns");
            persisted.Should().NotContain(
                value => value.Contains(secretPasscode, StringComparison.Ordinal),
                "the commissioning passcode must never reach a persisted column");
            persisted.Should().NotContain(
                value => value.Contains(secretNetworkKey, StringComparison.Ordinal),
                "the Thread network key must never reach a persisted column — it is a credential for the owner's mesh");
        }

        typeof(IOnboardingSessionStore).GetMethod(nameof(IOnboardingSessionStore.CreateAsync))!
            .GetParameters().Select(parameter => parameter.ParameterType)
            .Should().NotContain(typeof(OnboardingContext),
                "CreateAsync must not accept an onboarding context — its Thread dataset embeds the network key");
    }

    [Fact]
    public async Task Lifecycle_pending_to_commissioning_to_succeeded_persists_across_context_instances()
    {
        var clock = new MutableClock { UtcNow = T0 };
        var dbName = Guid.NewGuid().ToString();
        string id;

        await using (var db = NewDb(dbName))
        {
            id = (await NewStore(db, clock).CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        }

        clock.UtcNow = T0.AddMinutes(1);
        await using (var db = NewDb(dbName))
        {
            await NewStore(db, clock).BeginCommissioningAsync(id, CancellationToken.None);
        }
        await using (var db = NewDb(dbName))
        {
            (await db.OnboardingSessions.SingleAsync()).Status.Should().Be(OnboardingSessionStatus.Commissioning);
        }

        clock.UtcNow = T0.AddMinutes(2);
        await using (var db = NewDb(dbName))
        {
            await NewStore(db, clock).RecordCommissionedNodeAsync(id, "node-abc", CancellationToken.None);
        }

        clock.UtcNow = T0.AddMinutes(3);
        await using (var db = NewDb(dbName))
        {
            await NewStore(db, clock).SucceedAsync(id, "logical-device-42", CancellationToken.None);
        }

        await using (var db = NewDb(dbName))
        {
            var final = await db.OnboardingSessions.SingleAsync();
            final.Status.Should().Be(OnboardingSessionStatus.Succeeded);
            final.NodeId.Should().Be("node-abc");
            final.DeviceRef.Should().Be("logical-device-42");
            final.IsTerminal.Should().BeTrue();
        }
    }

    [Fact]
    public async Task FailAsync_records_a_terminal_failure_with_kind_and_reason()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var id = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        await store.BeginCommissioningAsync(id, CancellationToken.None);

        await store.FailAsync(id, OnboardingFailureKind.Terminal, "adapter rejected the passcode", CancellationToken.None);

        var reread = await db.OnboardingSessions.SingleAsync();
        reread.Status.Should().Be(OnboardingSessionStatus.Failed);
        reread.FailureKind.Should().Be(OnboardingFailureKind.Terminal);
        reread.FailureReason.Should().Be("adapter rejected the passcode");
    }

    [Fact]
    public async Task Bounded_transition_i_expires_an_idle_pending_session_as_terminal_abandoned()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var id = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;

        clock.UtcNow = T0.AddMinutes(59);
        (await store.ExpireIdlePendingAsync(CancellationToken.None)).Should().Be(0);
        (await db.OnboardingSessions.SingleAsync()).Status.Should().Be(OnboardingSessionStatus.Pending);

        clock.UtcNow = T0.AddMinutes(61);
        (await store.ExpireIdlePendingAsync(CancellationToken.None)).Should().Be(1);

        var swept = await db.OnboardingSessions.SingleAsync();
        swept.Status.Should().Be(OnboardingSessionStatus.Failed);
        swept.FailureKind.Should().Be(OnboardingFailureKind.Terminal);
    }

    [Fact]
    public async Task Bounded_transition_i_respects_activity_that_pushes_out_the_idle_ttl()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var created = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);

        created.Touch(T0.AddMinutes(50));
        db.OnboardingSessions.Update(created);
        await db.SaveChangesAsync();

        clock.UtcNow = T0.AddMinutes(61);
        (await store.ExpireIdlePendingAsync(CancellationToken.None)).Should().Be(0);
        (await db.OnboardingSessions.SingleAsync()).Status.Should().Be(OnboardingSessionStatus.Pending);
    }

    [Fact]
    public async Task TouchAsync_re_anchors_the_pending_idle_ttl_so_an_actively_polled_session_is_not_reaped()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var id = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;

        clock.UtcNow = T0.AddMinutes(50);
        await store.TouchAsync(id, Owner, CancellationToken.None);

        clock.UtcNow = T0.AddMinutes(61);
        (await store.ExpireIdlePendingAsync(CancellationToken.None)).Should().Be(0);
        (await db.OnboardingSessions.SingleAsync()).Status.Should().Be(OnboardingSessionStatus.Pending);
    }

    [Fact]
    public async Task TouchAsync_is_a_no_op_for_a_foreign_principal()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var id = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;

        clock.UtcNow = T0.AddMinutes(50);
        await store.TouchAsync(id, Other, CancellationToken.None);

        (await db.OnboardingSessions.SingleAsync()).LastActivityAtUtc.Should().Be(T0,
            "a cross-principal poll must never re-anchor another user's session");
    }

    [Fact]
    public async Task ReopenForRetryAsync_returns_a_retryable_failure_to_pending_and_clears_the_failure()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var id = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        await store.BeginCommissioningAsync(id, CancellationToken.None);
        await store.FailAsync(id, OnboardingFailureKind.Retryable, "transient adapter timeout", CancellationToken.None);

        clock.UtcNow = T0.AddMinutes(1);
        await store.ReopenForRetryAsync(id, CancellationToken.None);

        var reopened = await db.OnboardingSessions.SingleAsync();
        reopened.Status.Should().Be(OnboardingSessionStatus.Pending);
        reopened.FailureKind.Should().Be(OnboardingFailureKind.None);
        reopened.FailureReason.Should().BeNull();
        reopened.CompletedAtUtc.Should().BeNull("the session is live again, not terminal");
        await store.BeginCommissioningAsync(id, CancellationToken.None);
        (await db.OnboardingSessions.SingleAsync()).Status.Should().Be(OnboardingSessionStatus.Commissioning);
    }

    [Fact]
    public async Task ReopenForRetryAsync_on_a_terminal_failure_throws_and_never_resurrects_it()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var id = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        await store.FailAsync(id, OnboardingFailureKind.Terminal, "window expired", CancellationToken.None);

        var act = async () => await store.ReopenForRetryAsync(id, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        var session = await db.OnboardingSessions.SingleAsync();
        session.Status.Should().Be(OnboardingSessionStatus.Failed);
        session.FailureKind.Should().Be(OnboardingFailureKind.Terminal);
    }

    [Fact]
    public async Task Bounded_transition_ii_soft_adapter_timeout_is_retryable()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var id = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        await store.BeginCommissioningAsync(id, CancellationToken.None);

        clock.UtcNow = T0.AddMinutes(6);
        (await store.TimeOutStuckCommissioningAsync(CancellationToken.None)).Should().Be(1);

        var swept = await db.OnboardingSessions.SingleAsync();
        swept.Status.Should().Be(OnboardingSessionStatus.Failed);
        swept.FailureKind.Should().Be(OnboardingFailureKind.Retryable, "a soft adapter timeout is transient");
    }

    [Fact]
    public async Task Bounded_transition_ii_hard_deadline_is_terminal()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var id = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        await store.BeginCommissioningAsync(id, CancellationToken.None);

        clock.UtcNow = T0.AddMinutes(31);
        (await store.TimeOutStuckCommissioningAsync(CancellationToken.None)).Should().Be(1);

        var swept = await db.OnboardingSessions.SingleAsync();
        swept.Status.Should().Be(OnboardingSessionStatus.Failed);
        swept.FailureKind.Should().Be(OnboardingFailureKind.Terminal, "past the hard deadline a retry is pointless");
    }

    [Fact]
    public async Task Bounded_transition_ii_ignores_a_session_whose_node_is_already_commissioned()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var id = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        await store.BeginCommissioningAsync(id, CancellationToken.None);
        await store.RecordCommissionedNodeAsync(id, "node-xyz", CancellationToken.None);

        clock.UtcNow = T0.AddMinutes(31);
        (await store.TimeOutStuckCommissioningAsync(CancellationToken.None)).Should().Be(0);
        (await db.OnboardingSessions.SingleAsync()).Status.Should().Be(OnboardingSessionStatus.Commissioning);
    }

    [Fact]
    public async Task Bounded_transition_iii_fails_an_uncorrelated_commissioned_node_as_terminal()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var id = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        await store.BeginCommissioningAsync(id, CancellationToken.None);

        clock.UtcNow = T0.AddMinutes(2);
        await store.RecordCommissionedNodeAsync(id, "node-uncorrelated", CancellationToken.None);

        clock.UtcNow = T0.AddMinutes(6);
        (await store.TimeOutUncorrelatedCommissioningAsync(CancellationToken.None)).Should().Be(0);
        (await db.OnboardingSessions.SingleAsync()).Status.Should().Be(OnboardingSessionStatus.Commissioning);

        clock.UtcNow = T0.AddMinutes(8);
        (await store.TimeOutUncorrelatedCommissioningAsync(CancellationToken.None)).Should().Be(1);
        var swept = await db.OnboardingSessions.SingleAsync();
        swept.Status.Should().Be(OnboardingSessionStatus.Failed);
        swept.FailureKind.Should().Be(OnboardingFailureKind.Terminal);
    }

    [Fact]
    public async Task Bounded_transition_iii_under_PRODUCTION_defaults_outlasts_the_observed_correlation_latency()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock, new OnboardingSessionOptions());
        var id = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        await store.BeginCommissioningAsync(id, CancellationToken.None);
        await store.RecordCommissionedNodeAsync(id, "node-slow-interview", CancellationToken.None);

        clock.UtcNow = T0.AddMinutes(5.5);
        (await store.TimeOutUncorrelatedCommissioningAsync(CancellationToken.None)).Should().Be(0);
        (await db.OnboardingSessions.SingleAsync()).Status.Should().Be(OnboardingSessionStatus.Commissioning);

        clock.UtcNow = T0.AddMinutes(16);
        (await store.TimeOutUncorrelatedCommissioningAsync(CancellationToken.None)).Should().Be(1);
        (await db.OnboardingSessions.SingleAsync()).FailureKind.Should().Be(OnboardingFailureKind.Terminal);
    }

    [Fact]
    public async Task No_session_is_ever_left_stuck_in_commissioning_after_the_sweeps()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);

        var preNode = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        await store.BeginCommissioningAsync(preNode, CancellationToken.None);

        var postNode = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        await store.BeginCommissioningAsync(postNode, CancellationToken.None);
        await store.RecordCommissionedNodeAsync(postNode, "node-stuck", CancellationToken.None);

        clock.UtcNow = T0.AddDays(2);
        await store.ExpireIdlePendingAsync(CancellationToken.None);
        await store.TimeOutStuckCommissioningAsync(CancellationToken.None);
        await store.TimeOutUncorrelatedCommissioningAsync(CancellationToken.None);

        (await db.OnboardingSessions.CountAsync(s => s.Status == OnboardingSessionStatus.Commissioning))
            .Should().Be(0);
    }

    [Fact]
    public async Task PurgeTerminal_deletes_only_sessions_completed_beyond_retention()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);

        var oldId = (await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None)).Id;
        await store.BeginCommissioningAsync(oldId, CancellationToken.None);
        await store.FailAsync(oldId, OnboardingFailureKind.Terminal, "boom", CancellationToken.None);

        await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);

        clock.UtcNow = T0.AddMinutes(30);
        (await store.PurgeTerminalAsync(CancellationToken.None)).Should().Be(0);

        clock.UtcNow = T0.AddMinutes(61);
        (await store.PurgeTerminalAsync(CancellationToken.None)).Should().Be(1);

        (await db.OnboardingSessions.CountAsync()).Should().Be(1);
        (await db.OnboardingSessions.SingleAsync()).Status.Should().Be(OnboardingSessionStatus.Pending);
    }

    [Fact]
    public async Task FailIfPending_fails_a_pending_session_and_reports_that_it_did()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var created = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);

        var failed = await store.FailIfPendingAsync(
            created.Id, OnboardingFailureKind.Terminal, "invalid device address", CancellationToken.None);

        failed.Should().BeTrue();
        var row = await store.GetForSystemAsync(created.Id, CancellationToken.None);
        row!.Status.Should().Be(OnboardingSessionStatus.Failed);
        row.FailureKind.Should().Be(OnboardingFailureKind.Terminal);
        row.FailureReason.Should().Contain("invalid device address");
    }

    [Theory]
    [InlineData(OnboardingSessionStatus.Commissioning)]
    [InlineData(OnboardingSessionStatus.Failed)]
    [InlineData(OnboardingSessionStatus.Cancelled)]
    public async Task FailIfPending_refuses_a_session_that_is_no_longer_pending(OnboardingSessionStatus moved)
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var created = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);
        switch (moved)
        {
            case OnboardingSessionStatus.Commissioning:
                await store.BeginCommissioningAsync(created.Id, CancellationToken.None);
                break;
            case OnboardingSessionStatus.Cancelled:
                await store.CancelAsync(created.Id, CancellationToken.None);
                break;
            default:
                await store.FailAsync(created.Id, OnboardingFailureKind.Retryable, "earlier verdict", CancellationToken.None);
                break;
        }

        var failed = await store.FailIfPendingAsync(
            created.Id, OnboardingFailureKind.Terminal, "invalid device address", CancellationToken.None);

        failed.Should().BeFalse();
        var row = await store.GetForSystemAsync(created.Id, CancellationToken.None);
        row!.Status.Should().Be(moved);
        row.FailureReason.Should().NotContain("invalid device address",
            "the refused verdict must not reach the row even as a reason string");
    }

    [Fact]
    public async Task ReclaimForCommissionedNode_records_the_node_over_a_raced_failure()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var created = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);
        await store.BeginCommissioningAsync(created.Id, CancellationToken.None);
        await store.FailAsync(created.Id, OnboardingFailureKind.Retryable, "raced verdict", CancellationToken.None);

        clock.UtcNow = T0.AddSeconds(30);
        await store.ReclaimForCommissionedNodeAsync(created.Id, "0xABCD", CancellationToken.None);

        var row = await store.GetForSystemAsync(created.Id, CancellationToken.None);
        row!.Status.Should().Be(OnboardingSessionStatus.Commissioning);
        row.NodeId.Should().Be("0xABCD");
        row.NodeCommissionedAtUtc.Should().Be(T0.AddSeconds(30));
        row.FailureKind.Should().Be(OnboardingFailureKind.None);
        row.CompletedAtUtc.Should().BeNull();

        var correlatable = await store.FindCommissionedForDeviceAsync(PluginInstance, "0xABCD", CancellationToken.None);
        correlatable!.Id.Should().Be(created.Id, "an unrecorded node is invisible to the correlation lookup forever");
    }

    [Fact]
    public async Task ReclaimForCommissionedNode_leaves_a_succeeded_session_alone()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var created = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);
        await store.BeginCommissioningAsync(created.Id, CancellationToken.None);
        await store.RecordCommissionedNodeAsync(created.Id, "0xABCD", CancellationToken.None);
        await store.SucceedAsync(created.Id, "device-1", CancellationToken.None);

        var act = async () => await store.ReclaimForCommissionedNodeAsync(created.Id, "0xOTHER", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        var row = await store.GetForSystemAsync(created.Id, CancellationToken.None);
        row!.Status.Should().Be(OnboardingSessionStatus.Succeeded);
        row.NodeId.Should().Be("0xABCD");
    }


    [Fact]
    public async Task ReclaimForCommissionedNode_recovers_a_record_that_lost_a_real_concurrency_race()
    {
        var clock = new MutableClock { UtcNow = T0 };
        var dbName = Guid.NewGuid().ToString();
        await using var commissioning = NewDb(dbName);
        await using var racer = NewDb(dbName);
        var commissioningStore = NewStore(commissioning, clock);
        var racerStore = NewStore(racer, clock);

        var created = await commissioningStore.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);
        await commissioningStore.BeginCommissioningAsync(created.Id, CancellationToken.None);

        await racerStore.FailAsync(created.Id, OnboardingFailureKind.Retryable, "raced verdict", CancellationToken.None);

        clock.UtcNow = T0.AddSeconds(30);
        var record = async () => await commissioningStore.RecordCommissionedNodeAsync(created.Id, "0xABCD", CancellationToken.None);
        await record.Should().ThrowAsync<DbUpdateConcurrencyException>(
            "the scope holds a stale Commissioning entity, so the loss surfaces as the Version token rejecting the write");

        await commissioningStore.ReclaimForCommissionedNodeAsync(created.Id, "0xABCD", CancellationToken.None);

        var row = await racerStore.GetForSystemAsync(created.Id, CancellationToken.None);
        row!.Status.Should().Be(OnboardingSessionStatus.Commissioning);
        row.NodeId.Should().Be("0xABCD");
        row.FailureKind.Should().Be(OnboardingFailureKind.None);
    }

    [Theory]
    [InlineData(ContentionFailures.Ef10SaveChanges)]
    [InlineData(ContentionFailures.Ef11SaveChanges)]
    public async Task ReclaimForCommissionedNode_surfaces_a_deadlock_from_the_first_save(string shape)
    {
        var clock = new MutableClock { UtcNow = T0 };
        var faults = new FaultingSaveInterceptor();
        await using var db = NewDb(Guid.NewGuid().ToString(), faults);
        var store = NewStore(db, clock);
        var created = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);
        await store.BeginCommissioningAsync(created.Id, CancellationToken.None);
        await store.FailAsync(created.Id, OnboardingFailureKind.Retryable, "adapter timed out", CancellationToken.None);
        faults.Fault = ContentionFailures.Of(shape, PostgresErrorCodes.DeadlockDetected);

        var act = () => store.ReclaimForCommissionedNodeAsync(created.Id, "0xABCD", CancellationToken.None);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(faults.Fault);
        faults.Attempts.Should().Be(1);
    }

    [Theory]
    [InlineData(ContentionFailures.Ef10SaveChanges)]
    [InlineData(ContentionFailures.Ef11SaveChanges)]
    public async Task FailIfPending_surfaces_a_deadlock_rather_than_reporting_a_racer(string shape)
    {
        var clock = new MutableClock { UtcNow = T0 };
        var faults = new FaultingSaveInterceptor();
        await using var db = NewDb(Guid.NewGuid().ToString(), faults);
        var store = NewStore(db, clock);
        var created = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);
        faults.Fault = ContentionFailures.Of(shape, PostgresErrorCodes.SerializationFailure);

        var act = () => store.FailIfPendingAsync(created.Id, OnboardingFailureKind.Terminal, "invalid device address", CancellationToken.None);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(faults.Fault);
    }

    [Fact]
    public async Task FailIfPending_refuses_when_a_racer_wins_the_version_token_after_the_read()
    {
        var clock = new MutableClock { UtcNow = T0 };
        var dbName = Guid.NewGuid().ToString();
        await using var rejecting = NewDb(dbName);
        await using var racer = NewDb(dbName);
        var rejectingStore = NewStore(rejecting, clock);
        var racerStore = NewStore(racer, clock);

        var created = await rejectingStore.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);

        await racerStore.BeginCommissioningAsync(created.Id, CancellationToken.None);

        var failed = await rejectingStore.FailIfPendingAsync(
            created.Id, OnboardingFailureKind.Terminal, "invalid device address", CancellationToken.None);

        failed.Should().BeFalse();
        var row = await racerStore.GetForSystemAsync(created.Id, CancellationToken.None);
        row!.Status.Should().Be(OnboardingSessionStatus.Commissioning,
            "the racer owns the row; the refused verdict must not have persisted");
        row.FailureKind.Should().Be(OnboardingFailureKind.None);
    }

    [Fact]
    public async Task EscalateRetryableFailureToTerminal_stops_the_client_retrying_a_paired_node()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var created = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);
        await store.BeginCommissioningAsync(created.Id, CancellationToken.None);
        await store.FailAsync(created.Id, OnboardingFailureKind.Retryable, "raced verdict", CancellationToken.None);

        await store.EscalateRetryableFailureToTerminalAsync(created.Id, "do not retry", CancellationToken.None);

        var row = await store.GetForSystemAsync(created.Id, CancellationToken.None);
        row!.FailureKind.Should().Be(OnboardingFailureKind.Terminal);
        row.FailureReason.Should().Contain("do not retry");
    }

    [Fact]
    public async Task EscalateRetryableFailureToTerminal_leaves_a_commissioning_session_untouched()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var created = await store.CreateAsync(Owner, "matter", PluginInstance, CancellationToken.None);
        await store.BeginCommissioningAsync(created.Id, CancellationToken.None);

        await store.EscalateRetryableFailureToTerminalAsync(created.Id, "do not retry", CancellationToken.None);

        var row = await store.GetForSystemAsync(created.Id, CancellationToken.None);
        row!.Status.Should().Be(OnboardingSessionStatus.Commissioning);
        row.FailureKind.Should().Be(OnboardingFailureKind.None);
        row.FailureReason.Should().BeNull();
    }
}
