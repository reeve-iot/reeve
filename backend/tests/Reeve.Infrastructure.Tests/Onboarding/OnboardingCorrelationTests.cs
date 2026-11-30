using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Persistence;
using Reeve.PluginAbstractions.Onboarding;
using Xunit;

namespace Reeve.Infrastructure.Tests.Onboarding;

public sealed class OnboardingCorrelationTests
{
    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid InstanceG = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OtherInstance = Guid.Parse("44444444-4444-4444-4444-444444444444");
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

    private static OnboardingSessionStore NewStore(ReeveDbContext db, MutableClock clock) =>
        new(db, clock, Options.Create(DefaultOptions));

    private static OnboardingCorrelationService NewService(ReeveDbContext db, OnboardingSessionStore store) =>
        new(store, db, NullLogger<OnboardingCorrelationService>.Instance);

    private static async Task<Guid> SeedDeviceAsync(
        ReeveDbContext db, Guid instanceId, string externalId, DateTimeOffset createdAtUtc)
    {
        var source = new DeviceSource(instanceId, externalId, "Sensor", null, createdAtUtc);
        var device = new LogicalDevice(Guid.NewGuid(), "Sensor", "Matter Device", null, source, createdAtUtc);
        db.Add(device);
        await db.SaveChangesAsync(CancellationToken.None);
        return device.Id;
    }

    private static async Task<string> CommissionWithNodeAsync(
        OnboardingSessionStore store, Guid instanceId, string nodeId)
    {
        var id = (await store.CreateAsync(Owner, "matter", instanceId, CancellationToken.None)).Id;
        await store.BeginCommissioningAsync(id, CancellationToken.None);
        await store.RecordCommissionedNodeAsync(id, nodeId, CancellationToken.None);
        return id;
    }

    [Theory]
    [InlineData(ContentionFailures.Ef10SaveChanges)]
    [InlineData(ContentionFailures.Ef11SaveChanges)]
    [InlineData(ContentionFailures.Ef10Query)]
    [InlineData(ContentionFailures.Ef11Query)]
    public async Task A_lost_connection_on_the_success_write_surfaces_in_every_shape(string shape)
    {
        var clock = new MutableClock { UtcNow = T0 };
        var faults = new FaultingSaveInterceptor();
        await using var db = NewDb(Guid.NewGuid().ToString(), faults);
        var store = NewStore(db, clock);
        await CommissionWithNodeAsync(store, InstanceG, "node-abc");
        var fault = ContentionFailures.ConnectionLost(shape);
        faults.Fault = fault;

        var act = () => NewService(db, store).CorrelateDeviceAsync(InstanceG, "node-abc", "logical-42", CancellationToken.None);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(fault);
    }

    [Theory]
    [InlineData(ContentionFailures.Ef10SaveChanges)]
    [InlineData(ContentionFailures.Ef11SaveChanges)]
    [InlineData(ContentionFailures.Ef10Query)]
    [InlineData(ContentionFailures.Ef11Query)]
    public async Task A_deadlock_on_the_success_write_is_skipped_in_every_shape(string shape)
    {
        var clock = new MutableClock { UtcNow = T0 };
        var faults = new FaultingSaveInterceptor();
        await using var db = NewDb(Guid.NewGuid().ToString(), faults);
        var store = NewStore(db, clock);
        await CommissionWithNodeAsync(store, InstanceG, "node-abc");
        faults.Fault = ContentionFailures.Of(shape, PostgresErrorCodes.DeadlockDetected);

        var act = () => NewService(db, store).CorrelateDeviceAsync(InstanceG, "node-abc", "logical-42", CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Correlation_flips_the_matching_commissioning_session_to_succeeded_with_the_device_ref()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var id = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        (await store.GetForSystemAsync(id, CancellationToken.None))!.Status
            .Should().Be(OnboardingSessionStatus.Commissioning, "the session must not succeed before device-sync correlation");

        await service.CorrelateDeviceAsync(InstanceG, "node-abc", "logical-42", CancellationToken.None);

        var reread = await store.GetForSystemAsync(id, CancellationToken.None);
        reread!.Status.Should().Be(OnboardingSessionStatus.Succeeded);
        reread.DeviceRef.Should().Be("logical-42");
    }

    [Fact]
    public async Task Correlation_confirms_the_succeeded_state_via_the_system_scoped_accessor()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var logger = new CapturingLogger<OnboardingCorrelationService>();
        var service = new OnboardingCorrelationService(store, db, logger);

        await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        await service.CorrelateDeviceAsync(InstanceG, "node-abc", "logical-42", CancellationToken.None);

        logger.Entries.Should().ContainSingle(e => e.Contains("logical-42") && e.Contains("now Succeeded"));
    }

    [Theory]
    [InlineData("node-abc/3")]
    [InlineData("node-abc-1")]
    [InlineData("node-abc_2")]
    [InlineData("node-abc:4")]
    [InlineData("node-abc.5")]
    public async Task Correlation_matches_a_delimiter_suffixed_source_id(string externalId)
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var id = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        await service.CorrelateDeviceAsync(InstanceG, externalId, "logical-77", CancellationToken.None);

        var reread = await store.GetForSystemAsync(id, CancellationToken.None);
        reread!.Status.Should().Be(OnboardingSessionStatus.Succeeded);
        reread.DeviceRef.Should().Be("logical-77");
    }

    [Fact]
    public async Task Correlation_does_not_false_match_a_bare_prefix_without_a_delimiter_boundary()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var id = await CommissionWithNodeAsync(store, InstanceG, "12");

        await service.CorrelateDeviceAsync(InstanceG, "123", "logical-bad", CancellationToken.None);

        (await store.GetForSystemAsync(id, CancellationToken.None))!.Status
            .Should().Be(OnboardingSessionStatus.Commissioning, "node 12 must not swallow node 123");
    }

    [Fact]
    public async Task Correlation_ignores_a_matching_node_on_a_different_plugin_instance()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var id = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        await service.CorrelateDeviceAsync(OtherInstance, "node-abc", "logical-other", CancellationToken.None);

        (await store.GetForSystemAsync(id, CancellationToken.None))!.Status
            .Should().Be(OnboardingSessionStatus.Commissioning, "a device on another plugin instance is not this session's node");
    }

    [Fact]
    public async Task Correlation_ignores_a_pending_session_that_has_no_node_yet()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var id = (await store.CreateAsync(Owner, "matter", InstanceG, CancellationToken.None)).Id;

        await service.CorrelateDeviceAsync(InstanceG, "node-abc", "logical-x", CancellationToken.None);

        (await store.GetForSystemAsync(id, CancellationToken.None))!.Status
            .Should().Be(OnboardingSessionStatus.Pending, "a session with no commissioned node cannot be correlated");
    }

    [Fact]
    public async Task Correlation_does_not_retouch_an_already_failed_session()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var id = await CommissionWithNodeAsync(store, InstanceG, "node-abc");
        await store.FailAsync(id, OnboardingFailureKind.Terminal, "gave up", CancellationToken.None);

        await service.CorrelateDeviceAsync(InstanceG, "node-abc", "logical-late", CancellationToken.None);

        var reread = await store.GetForSystemAsync(id, CancellationToken.None);
        reread!.Status.Should().Be(OnboardingSessionStatus.Failed, "a failed session must not be resurrected to succeeded");
        reread.DeviceRef.Should().BeNull();
    }

    [Fact]
    public async Task Correlation_is_idempotent_on_a_repeated_call_for_the_same_device()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var id = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        await service.CorrelateDeviceAsync(InstanceG, "node-abc", "logical-42", CancellationToken.None);

        Func<Task> second = () => service.CorrelateDeviceAsync(InstanceG, "node-abc", "logical-42", CancellationToken.None);
        await second.Should().NotThrowAsync("re-correlation must be a best-effort no-op, never a throw");

        var reread = await store.GetForSystemAsync(id, CancellationToken.None);
        reread!.Status.Should().Be(OnboardingSessionStatus.Succeeded);
        reread.DeviceRef.Should().Be("logical-42", "the device ref must not change on a repeated correlation");
    }

    [Fact]
    public async Task Correlation_is_a_noop_when_no_session_matches()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var id = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        Func<Task> act = () => service.CorrelateDeviceAsync(InstanceG, "some-other-device", "logical-999", CancellationToken.None);
        await act.Should().NotThrowAsync();

        (await store.GetForSystemAsync(id, CancellationToken.None))!.Status
            .Should().Be(OnboardingSessionStatus.Commissioning, "an unrelated device-sync must leave in-flight sessions untouched");
    }

    [Fact]
    public async Task Reverse_correlation_backfills_a_device_that_already_exists_for_the_node()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var deviceId = await SeedDeviceAsync(db, InstanceG, "node-abc:1", T0);
        var sessionId = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        await service.CorrelateCommissionedNodeAsync(InstanceG, "node-abc", CancellationToken.None);

        var reread = await store.GetForSystemAsync(sessionId, CancellationToken.None);
        reread!.Status.Should().Be(OnboardingSessionStatus.Succeeded, "the already-created device must backfill the missed correlation");
        reread.DeviceRef.Should().Be(deviceId.ToString(), "the session must point to the device device-sync created");
    }

    [Fact]
    public async Task Reverse_correlation_survives_a_source_with_no_logical_device()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        db.Add(new DeviceSource(InstanceG, "422621196119297:1", "Sensor", null, T0));
        await db.SaveChangesAsync(CancellationToken.None);

        var deviceId = await SeedDeviceAsync(db, InstanceG, "node-abc:1", T0);
        var sessionId = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        await service.CorrelateCommissionedNodeAsync(InstanceG, "node-abc", CancellationToken.None);

        var reread = await store.GetForSystemAsync(sessionId, CancellationToken.None);
        reread!.Status.Should().Be(OnboardingSessionStatus.Succeeded,
            "an unattached source elsewhere in the instance says nothing about this node's device");
        reread.DeviceRef.Should().Be(deviceId.ToString());
    }

    [Fact]
    public async Task Reverse_correlation_matches_an_exact_source_id()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var deviceId = await SeedDeviceAsync(db, InstanceG, "node-abc", T0);
        var sessionId = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        await service.CorrelateCommissionedNodeAsync(InstanceG, "node-abc", CancellationToken.None);

        var reread = await store.GetForSystemAsync(sessionId, CancellationToken.None);
        reread!.Status.Should().Be(OnboardingSessionStatus.Succeeded);
        reread.DeviceRef.Should().Be(deviceId.ToString());
    }

    [Fact]
    public async Task Reverse_correlation_is_a_noop_when_no_device_exists_yet()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var sessionId = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        Func<Task> act = () => service.CorrelateCommissionedNodeAsync(InstanceG, "node-abc", CancellationToken.None);
        await act.Should().NotThrowAsync();

        (await store.GetForSystemAsync(sessionId, CancellationToken.None))!.Status
            .Should().Be(OnboardingSessionStatus.Commissioning, "with no device yet the session must stay Commissioning for the forward path");
    }

    [Fact]
    public async Task Reverse_correlation_ignores_a_device_on_a_different_plugin_instance()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        await SeedDeviceAsync(db, OtherInstance, "node-abc:1", T0);
        var sessionId = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        await service.CorrelateCommissionedNodeAsync(InstanceG, "node-abc", CancellationToken.None);

        (await store.GetForSystemAsync(sessionId, CancellationToken.None))!.Status
            .Should().Be(OnboardingSessionStatus.Commissioning, "a device on another plugin instance is not this session's node");
    }

    [Fact]
    public async Task Reverse_correlation_does_not_false_match_a_bare_prefix()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        await SeedDeviceAsync(db, InstanceG, "123", T0);
        var sessionId = await CommissionWithNodeAsync(store, InstanceG, "12");

        await service.CorrelateCommissionedNodeAsync(InstanceG, "12", CancellationToken.None);

        (await store.GetForSystemAsync(sessionId, CancellationToken.None))!.Status
            .Should().Be(OnboardingSessionStatus.Commissioning, "node 12 must not swallow device 123");
    }

    [Fact]
    public async Task Reverse_then_forward_correlation_is_idempotent()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var service = NewService(db, store);

        var deviceId = await SeedDeviceAsync(db, InstanceG, "node-abc:1", T0);
        var sessionId = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        await service.CorrelateCommissionedNodeAsync(InstanceG, "node-abc", CancellationToken.None);

        Func<Task> forwardToo = () => service.CorrelateDeviceAsync(InstanceG, "node-abc:1", deviceId.ToString(), CancellationToken.None);
        await forwardToo.Should().NotThrowAsync("a later device-sync correlation for the same device must be a no-op");

        var reread = await store.GetForSystemAsync(sessionId, CancellationToken.None);
        reread!.Status.Should().Be(OnboardingSessionStatus.Succeeded);
        reread.DeviceRef.Should().Be(deviceId.ToString());
    }

    [Fact]
    public async Task FindCommissionedForDevice_prefers_the_most_recently_commissioned_candidate()
    {
        var clock = new MutableClock { UtcNow = T0 };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);

        clock.UtcNow = T0;
        var older = await CommissionWithNodeAsync(store, InstanceG, "node-abc");
        clock.UtcNow = T0.AddMinutes(1);
        var newer = await CommissionWithNodeAsync(store, InstanceG, "node-abc");

        var match = await store.FindCommissionedForDeviceAsync(InstanceG, "node-abc", CancellationToken.None);

        match.Should().NotBeNull();
        match!.Id.Should().Be(newer, "the most-recently-commissioned candidate wins a tie");
        match.Id.Should().NotBe(older);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Entries { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(formatter(state, exception));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}
