using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Api.Hubs;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.DependencyInjection;

namespace Reeve.Api.Tests.Hubs;

public sealed class AdminConnectionRegistryTests
{
    [Fact]
    public async Task Hosted_backstop_rechecks_on_three_ticks_and_removes_a_revoked_connection_without_a_signal()
    {
        var interval = TimeSpan.FromSeconds(1);
        var clock = new ManualTimeProvider();
        var registry = new AdminConnectionRegistry();
        var userId = Guid.NewGuid();
        var removed = false;
        AddConnection(registry, userId, "admin", () => { removed = true; return Task.CompletedTask; }, clock.GetUtcNow());
        var checks = new TickChecks();
        var lookup = Substitute.For<IAdminPermissionLookup>();
        lookup.GetHeldCodesAsync(userId, Arg.Any<CancellationToken>()).Returns(_ => checks.CheckAsync());
        using var provider = new ServiceCollection().AddScoped<IAdminPermissionLookup>(_ => lookup).BuildServiceProvider();
        var service = CreateHostedService(registry, provider, clock, interval, interval * 10);
        var passes = new PassSignals();
        service.PassCompleted = passes.Completed;
        await service.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await clock.TimerCreated;
        try
        {
            for (var tick = 1; tick <= 3; tick++)
            {
                checks.Authorized = tick < 3;
                clock.Advance(interval);
                await passes.WaitAsync(tick);
                removed.Should().Be(tick == 3);
            }
            await lookup.Received(3).GetHeldCodesAsync(userId, Arg.Any<CancellationToken>());
        }
        finally { await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task Hosted_backstop_leaves_the_group_after_check_failures_and_rejoins_when_checks_recover()
    {
        var interval = TimeSpan.FromSeconds(1);
        var clock = new ManualTimeProvider();
        var registry = new AdminConnectionRegistry();
        var userId = Guid.NewGuid();
        var removed = 0;
        var added = 0;
        AddConnection(registry, userId, "outage", () => { removed++; return Task.CompletedTask; }, clock.GetUtcNow(), () => { added++; return Task.CompletedTask; });
        var checks = new TickChecks { Throws = true };
        var passes = new PassSignals();
        var lookup = Substitute.For<IAdminPermissionLookup>();
        lookup.GetHeldCodesAsync(userId, Arg.Any<CancellationToken>()).Returns(_ => checks.CheckAsync());
        using var provider = new ServiceCollection().AddScoped<IAdminPermissionLookup>(_ => lookup).BuildServiceProvider();
        var service = CreateHostedService(registry, provider, clock, interval, interval * 2);
        service.PassCompleted = passes.Completed;
        await service.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await clock.TimerCreated;
        try
        {
            clock.Advance(interval);
            await passes.WaitAsync(1);
            registry.Count.Should().Be(1);
            removed.Should().Be(0);

            clock.Advance(interval);
            await passes.WaitAsync(2);
            registry.Count.Should().Be(1);
            removed.Should().Be(1);
            added.Should().Be(0);

            checks.Throws = false;
            checks.Authorized = true;
            clock.Advance(interval);
            await passes.WaitAsync(3);
            registry.Count.Should().Be(1);
            removed.Should().Be(1);
            added.Should().Be(1);
        }
        finally { await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task Recheck_keeps_users_with_admin_permission_and_removes_users_whose_role_lost_it()
    {
        var registry = new AdminConnectionRegistry();
        var admin = Guid.NewGuid();
        var revoked = Guid.NewGuid();
        var removed = new List<string>();
        var now = DateTimeOffset.UtcNow;
        AddConnection(registry, admin, "admin", () => { removed.Add("admin"); return Task.CompletedTask; }, now);
        AddConnection(registry, revoked, "revoked", () => { removed.Add("revoked"); return Task.CompletedTask; }, now);
        var lookup = Substitute.For<IAdminPermissionLookup>();
        lookup.GetHeldCodesAsync(admin, Arg.Any<CancellationToken>()).Returns(Held(true));
        lookup.GetHeldCodesAsync(revoked, Arg.Any<CancellationToken>()).Returns(Held(false));
        using var provider = new ServiceCollection().AddScoped<IAdminPermissionLookup>(_ => lookup).BuildServiceProvider();
        var service = CreateHostedService(registry, provider, TimeProvider.System, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));

        await service.RecheckAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        removed.Should().Equal("revoked");
        registry.Count.Should().Be(1);
        await lookup.Received(1).GetHeldCodesAsync(admin, Arg.Any<CancellationToken>()).WaitAsync(TimeSpan.FromSeconds(5));
        await lookup.Received(1).GetHeldCodesAsync(revoked, Arg.Any<CancellationToken>()).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task The_service_removes_a_token_connection_once_the_token_is_no_longer_live_whatever_its_owner_holds()
    {
        var registry = new AdminConnectionRegistry();
        var owner = Guid.NewGuid();
        var tokenId = Guid.NewGuid();
        var removed = new List<string>();
        registry.Add(owner, "pat", Held(true), _ => Task.CompletedTask, group => { removed.Add(group); return Task.CompletedTask; },
            DateTimeOffset.UtcNow, new AdminConnectionScope(Held(true), tokenId, true));
        var lookup = Substitute.For<IAdminPermissionLookup>();
        lookup.GetHeldCodesAsync(owner, Arg.Any<CancellationToken>()).Returns(Held(true));
        lookup.IsTokenLiveAsync(tokenId, Arg.Any<CancellationToken>()).Returns(false);
        using var provider = new ServiceCollection().AddScoped<IAdminPermissionLookup>(_ => lookup).BuildServiceProvider();
        var service = CreateHostedService(registry, provider, TimeProvider.System, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));

        await service.RecheckAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        removed.Should().NotBeEmpty();
        registry.Count.Should().Be(0);
    }

    [Fact]
    public async Task Recheck_cancels_a_permission_lookup_when_its_timeout_expires()
    {
        var registry = new AdminConnectionRegistry();
        AddConnection(registry, Guid.NewGuid(), "slow", () => Task.CompletedTask, DateTimeOffset.UtcNow);
        var lookupObservedCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = 0;

        await registry.RecheckAsync(async (_, token) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                lookupObservedCancellation.TrySetResult();
                throw;
            }
            return Held(true);
        }, () => DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(100),
            TimeProvider.System, CancellationToken.None, _ => failures++)
            .WaitAsync(TimeSpan.FromSeconds(5));

        await lookupObservedCancellation.Task.WaitAsync(TimeSpan.FromSeconds(1));
        failures.Should().Be(1);
        registry.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_check_timed_out_by_the_injected_clock_cancels_the_lookup()
    {
        var clock = new ManualTimeProvider();
        var registry = new AdminConnectionRegistry();
        AddConnection(registry, Guid.NewGuid(), "slow", () => Task.CompletedTask, clock.GetUtcNow());
        var lookupObservedCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timersCreated = new SemaphoreSlim(0);
        clock.OnTimerCreated = () => timersCreated.Release();

        var pass = registry.RecheckAsync(async (_, token) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { lookupObservedCancellation.TrySetResult(); throw; }
            return Held(true);
        }, clock.GetUtcNow, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2), clock, CancellationToken.None);
        await timersCreated.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(2));
        await pass.WaitAsync(TimeSpan.FromSeconds(5));

        await lookupObservedCancellation.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("Interval")]
    [InlineData("CheckTimeout")]
    [InlineData("RecheckGrace")]
    public void Options_validator_rejects_invalid_timing_values(string invalidOption)
    {
        var options = new AdminPermissionRevalidationOptions();
        switch (invalidOption)
        {
            case "Interval": options.Interval = TimeSpan.Zero; break;
            case "CheckTimeout": options.CheckTimeout = TimeSpan.Zero; break;
            case "RecheckGrace": options.RecheckGrace = TimeSpan.FromTicks(-1); break;
        }

        var result = new AdminPermissionRevalidationOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.Failures.Should().ContainSingle();
    }

    [Fact]
    public void Options_validator_accepts_defaults_and_zero_recheck_grace()
    {
        var validator = new AdminPermissionRevalidationOptionsValidator();

        validator.Validate(null, new AdminPermissionRevalidationOptions()).Succeeded.Should().BeTrue();
        validator.Validate(null, new AdminPermissionRevalidationOptions { RecheckGrace = TimeSpan.Zero }).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("Interval", 0)]
    [InlineData("Interval", 42949672950000)]
    [InlineData("CheckTimeout", 0)]
    [InlineData("CheckTimeout", 42949672950000)]
    public void Options_validator_rejects_timing_values_outside_timer_limits(string optionName, long ticks)
    {
        var options = new AdminPermissionRevalidationOptions();
        if (optionName == "Interval") options.Interval = TimeSpan.FromTicks(ticks);
        else options.CheckTimeout = TimeSpan.FromTicks(ticks);

        new AdminPermissionRevalidationOptionsValidator().Validate(null, options).Failed.Should().BeTrue();
    }

    [Theory]
    [InlineData("Interval", 10000)]
    [InlineData("Interval", 42949672940000)]
    [InlineData("CheckTimeout", 10000)]
    [InlineData("CheckTimeout", 42949672940000)]
    public void Options_validator_accepts_exact_timer_boundaries(string optionName, long ticks)
    {
        var options = new AdminPermissionRevalidationOptions();
        if (optionName == "Interval") options.Interval = TimeSpan.FromTicks(ticks);
        else options.CheckTimeout = TimeSpan.FromTicks(ticks);

        new AdminPermissionRevalidationOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task Program_options_registration_fails_startup_for_invalid_timing()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AdminPermissionRevalidation:Interval"] = "00:00:00.0005",
        }).Build();
        var services = new ServiceCollection();
        services.AddAdminPermissionRevalidationOptions(configuration);
        using var provider = services.BuildServiceProvider();

        var validateStartup = () => StartupOptionsValidation.ValidateAsync(provider);

        await validateStartup.Should().ThrowAsync<OptionsValidationException>();
    }

    private static readonly string PermissionGroup = AdminHubGroups.Permission(PermissionCodes.IntegrationsManage);

    private static IReadOnlySet<string> Held(bool holdsIntegrationsManage) =>
        holdsIntegrationsManage ? new HashSet<string> { PermissionCodes.IntegrationsManage } : new HashSet<string>();

    private static void AddConnection(AdminConnectionRegistry registry, Guid userId, string connectionId, Func<Task> leave,
        DateTimeOffset checkedAt, Func<Task>? join = null) =>
        registry.Add(userId, connectionId, Held(true),
            group => group == PermissionGroup && join is not null ? join() : Task.CompletedTask,
            group => group == PermissionGroup ? leave() : Task.CompletedTask, checkedAt);

    private static AdminPermissionRevalidationService CreateHostedService(AdminConnectionRegistry registry,
        ServiceProvider provider, TimeProvider clock, TimeSpan interval, TimeSpan grace,
        IAdminPermissionRecheckNotifier? notifier = null) =>
        new(registry, provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AdminPermissionRevalidationService>.Instance, clock,
            Options.Create(new AdminPermissionRevalidationOptions { Interval = interval, RecheckGrace = grace }),
            notifier ?? new TestNotifier());

    private sealed class TestNotifier : IAdminPermissionRecheckNotifier
    {
        public event Action? Requested;
        public void Request() => Requested?.Invoke();
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        private readonly List<ManualTimer> timers = [];
        private readonly TaskCompletionSource timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? OnTimerCreated { get; set; }
        public Task TimerCreated => timerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        public override DateTimeOffset GetUtcNow() => now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, dueTime, period);
            lock (timers) timers.Add(timer);
            timerCreated.TrySetResult();
            OnTimerCreated?.Invoke();
            return timer;
        }

        public void Advance(TimeSpan amount)
        {
            var target = now + amount;
            while (true)
            {
                ManualTimer? next;
                lock (timers) next = timers.Where(timer => timer.Next <= target).OrderBy(timer => timer.Next).FirstOrDefault();
                if (next is null) break;
                now = next.Next;
                next.Fire();
            }
            now = target;
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state,
            TimeSpan dueTime, TimeSpan period) : ITimer
        {
            public DateTimeOffset Next { get; private set; } = owner.now + dueTime;
            private TimeSpan Period { get; set; } = period;
            private bool Disposed { get; set; }
            public bool Change(TimeSpan newDueTime, TimeSpan newPeriod)
            {
                if (Disposed) return false;
                Next = owner.now + newDueTime;
                Period = newPeriod;
                return true;
            }
            public void Fire()
            {
                if (Disposed) return;
                Next = Period == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : Next + Period;
                callback(state);
            }
            public void Dispose()
            {
                Disposed = true;
                lock (owner.timers) owner.timers.Remove(this);
            }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class PassSignals
    {
        private readonly TaskCompletionSource[] done = Enumerable.Range(0, 8)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        private int count;
        public void Completed() => done[Interlocked.Increment(ref count) - 1].TrySetResult();
        public Task WaitAsync(int pass) => done[pass - 1].Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class TickChecks
    {
        private readonly TaskCompletionSource[] completions =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
        ];
        private int count;
        public bool Authorized { get; set; } = true;
        public bool Throws { get; set; }

        public Task<IReadOnlySet<string>> CheckAsync()
        {
            var index = Interlocked.Increment(ref count) - 1;
            completions[index].TrySetResult();
            return Throws ? Task.FromException<IReadOnlySet<string>>(new InvalidOperationException()) : Task.FromResult(Held(Authorized));
        }

        public Task WaitForCheckAsync(int expectedCount) => completions[expectedCount - 1].Task;
    }

    [Fact]
    public async Task A_user_who_loses_one_permission_leaves_only_that_permissions_group()
    {
        var registry = new AdminConnectionRegistry();
        var user = Guid.NewGuid();
        var left = new List<string>();
        var held = new HashSet<string> { PermissionCodes.HomeManage, PermissionCodes.IntegrationsManage };
        registry.Add(user, "c", held, _ => Task.CompletedTask, group => { left.Add(group); return Task.CompletedTask; }, DateTimeOffset.UtcNow);

        await registry.RecheckAsync((_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { PermissionCodes.HomeManage }),
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(15), CancellationToken.None);

        left.Should().Equal(AdminHubGroups.Permission(PermissionCodes.IntegrationsManage));
        registry.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_user_who_gains_a_permission_while_connected_joins_that_permissions_group_and_keeps_the_rest()
    {
        var registry = new AdminConnectionRegistry();
        var user = Guid.NewGuid();
        var joined = new List<string>();
        var left = new List<string>();
        registry.Add(user, "c", new HashSet<string> { PermissionCodes.HomeManage }, group => { joined.Add(group); return Task.CompletedTask; },
            group => { left.Add(group); return Task.CompletedTask; }, DateTimeOffset.UtcNow);

        await registry.RecheckAsync((_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { PermissionCodes.HomeManage, PermissionCodes.EgressView }),
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(15), CancellationToken.None);

        joined.Should().Equal(AdminHubGroups.Permission(PermissionCodes.EgressView));
        left.Should().BeEmpty();
    }

    [Fact]
    public async Task A_user_who_loses_every_permission_leaves_every_group_including_their_own()
    {
        var registry = new AdminConnectionRegistry();
        var user = Guid.NewGuid();
        var left = new List<string>();
        registry.Add(user, "c", new HashSet<string> { PermissionCodes.HomeManage, PermissionCodes.DevicesManage }, _ => Task.CompletedTask,
            group => { left.Add(group); return Task.CompletedTask; }, DateTimeOffset.UtcNow);

        await registry.RecheckAsync((_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()),
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(15), CancellationToken.None);

        left.Should().BeEquivalentTo([AdminHubGroups.Permission(PermissionCodes.HomeManage), AdminHubGroups.Permission(PermissionCodes.DevicesManage), AdminHubGroups.User(user)]);
        registry.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_user_who_loses_the_last_subject_permission_leaves_their_own_group_but_keeps_the_others()
    {
        var registry = new AdminConnectionRegistry();
        var user = Guid.NewGuid();
        var left = new List<string>();
        registry.Add(user, "c", new HashSet<string> { PermissionCodes.HomeManage, PermissionCodes.DevicesManage }, _ => Task.CompletedTask,
            group => { left.Add(group); return Task.CompletedTask; }, DateTimeOffset.UtcNow);

        await registry.RecheckAsync((_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { PermissionCodes.HomeManage }),
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(15), CancellationToken.None);

        left.Should().BeEquivalentTo([AdminHubGroups.Permission(PermissionCodes.DevicesManage), AdminHubGroups.User(user)]);
        registry.Count.Should().Be(1);
    }

    [Fact]
    public async Task Recheck_keeps_running_after_one_lookup_throws_and_removes_after_grace()
    {
        var registry = new AdminConnectionRegistry();
        var removed = new List<string>();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        AddConnection(registry, first, "throws", () => { removed.Add("throws"); return Task.CompletedTask; }, now);
        AddConnection(registry, second, "revoked", () => { removed.Add("revoked"); return Task.CompletedTask; }, now);
        var failed = 0;
        await registry.RecheckAsync((user, _) => user == first
                ? Task.FromException<IReadOnlySet<string>>(new InvalidOperationException()) : Task.FromResult(Held(false)),
            now, TimeSpan.FromSeconds(15), CancellationToken.None, _ => failed++);
        failed.Should().Be(1);
        removed.Should().Equal("revoked");
        await registry.RecheckAsync((user, _) => user == first
                ? Task.FromException<IReadOnlySet<string>>(new InvalidOperationException()) : Task.FromResult(Held(false)),
            now.AddSeconds(16), TimeSpan.FromSeconds(15), CancellationToken.None);
        removed.Should().Equal("revoked", "throws");
        registry.Count.Should().Be(1);
    }

    [Fact]
    public async Task Recheck_removes_only_connections_whose_user_lost_permission()
    {
        var registry = new AdminConnectionRegistry();
        var revokedUser = Guid.NewGuid();
        var retainedUser = Guid.NewGuid();
        var removed = new List<string>();
        var now = DateTimeOffset.UtcNow;
        AddConnection(registry, revokedUser, "revoked", () => { removed.Add("revoked"); return Task.CompletedTask; }, now);
        AddConnection(registry, retainedUser, "retained", () => { removed.Add("retained"); return Task.CompletedTask; }, now);

        await registry.RecheckAsync((userId, _) => Task.FromResult(Held(userId == retainedUser)), now, TimeSpan.FromSeconds(15), CancellationToken.None);

        removed.Should().Equal("revoked");
        await registry.RecheckAsync((_, _) => Task.FromResult(Held(true)), now.AddSeconds(16), TimeSpan.FromSeconds(15), CancellationToken.None);
        removed.Should().Equal("revoked");
    }

    [Fact]
    public async Task Recheck_transitions_through_grace_outage_rejoin_and_denial_without_rejoining_denied_connection()
    {
        var clock = new ManualTimeProvider();
        var registry = new AdminConnectionRegistry();
        var user = Guid.NewGuid();
        var group = true;
        var adds = 0;
        var removes = 0;
        AddConnection(registry, user, "admin", () => { group = false; removes++; return Task.CompletedTask; }, clock.GetUtcNow(),
            () => { group = true; adds++; return Task.CompletedTask; });
        Func<Guid, CancellationToken, Task<IReadOnlySet<string>>> fails = (_, _) => Task.FromException<IReadOnlySet<string>>(new InvalidOperationException());
        var timeoutTimerCreated = new SemaphoreSlim(0);
        clock.OnTimerCreated = () => timeoutTimerCreated.Release();

        await registry.RecheckAsync(fails, clock.GetUtcNow, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), clock, CancellationToken.None);
        await timeoutTimerCreated.WaitAsync(TimeSpan.FromSeconds(5));
        group.Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(11));
        var stalledOutageCheck = registry.RecheckAsync((_, _) => new TaskCompletionSource<IReadOnlySet<string>>(TaskCreationOptions.RunContinuationsAsynchronously).Task,
            clock.GetUtcNow, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), clock, CancellationToken.None);
        await timeoutTimerCreated.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(2));
        await stalledOutageCheck;
        group.Should().BeFalse();
        await registry.RecheckAsync((_, _) => Task.FromResult(Held(true)), clock.GetUtcNow, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), clock, CancellationToken.None);
        group.Should().BeTrue();
        adds.Should().Be(1);
        await registry.RecheckAsync((_, _) => Task.FromResult(Held(false)), clock.GetUtcNow, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), clock, CancellationToken.None);
        group.Should().BeFalse();
        await registry.RecheckAsync((_, _) => Task.FromResult(Held(true)), clock.GetUtcNow, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), clock, CancellationToken.None);
        adds.Should().Be(1);
        removes.Should().Be(2);
        registry.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_stalled_check_cannot_keep_a_connection_in_the_group_past_the_grace_plus_one_check_timeout()
    {
        var clock = new ManualTimeProvider();
        var registry = new AdminConnectionRegistry();
        var removed = false;
        AddConnection(registry, Guid.NewGuid(), "slow", () => { removed = true; return Task.CompletedTask; }, clock.GetUtcNow());
        var timersCreated = new SemaphoreSlim(0);
        clock.OnTimerCreated = () => timersCreated.Release();
        async Task StalledPassAsync()
        {
            var stalled = new TaskCompletionSource<IReadOnlySet<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pass = registry.RecheckAsync((_, _) => stalled.Task, clock.GetUtcNow, TimeSpan.FromSeconds(3),
                TimeSpan.FromSeconds(2), clock, CancellationToken.None);
            await timersCreated.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromSeconds(2));
            await pass.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await StalledPassAsync();
        removed.Should().BeFalse("the check gave up at 2 s, inside the 3 s grace");
        await StalledPassAsync();
        removed.Should().BeTrue("the second check gave up at 4 s, and the grace is judged when the check completes");
    }

    [Fact]
    public async Task A_local_authorization_change_rechecks_on_the_publishing_replica_without_a_bus_message_or_tick()
    {
        var clock = new ManualTimeProvider();
        var registry = new AdminConnectionRegistry();
        var userId = Guid.NewGuid();
        var removed = false;
        AddConnection(registry, userId, "admin", () => { removed = true; return Task.CompletedTask; }, clock.GetUtcNow());
        var lookup = Substitute.For<IAdminPermissionLookup>();
        lookup.GetHeldCodesAsync(userId, Arg.Any<CancellationToken>()).Returns(Held(false));
        using var provider = new ServiceCollection().AddScoped<IAdminPermissionLookup>(_ => lookup).BuildServiceProvider();
        var notifier = new TestNotifier();
        var service = CreateHostedService(registry, provider, clock, TimeSpan.FromHours(1), TimeSpan.FromSeconds(15), notifier);
        var passes = new PassSignals();
        service.PassCompleted = passes.Completed;
        await service.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await clock.TimerCreated;
        try
        {
            notifier.Request();
            await passes.WaitAsync(1);
            removed.Should().BeTrue();
        }
        finally { await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task A_stopped_service_ignores_local_recheck_requests()
    {
        var clock = new ManualTimeProvider();
        var registry = new AdminConnectionRegistry();
        var userId = Guid.NewGuid();
        var checks = 0;
        AddConnection(registry, userId, "admin", () => Task.CompletedTask, clock.GetUtcNow());
        var lookup = Substitute.For<IAdminPermissionLookup>();
        lookup.GetHeldCodesAsync(userId, Arg.Any<CancellationToken>()).Returns(_ => { checks++; return Task.FromResult(Held(true)); });
        using var provider = new ServiceCollection().AddScoped<IAdminPermissionLookup>(_ => lookup).BuildServiceProvider();
        var notifier = new TestNotifier();
        var service = CreateHostedService(registry, provider, clock, TimeSpan.FromHours(1), TimeSpan.FromSeconds(15), notifier);
        await service.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await clock.TimerCreated;
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        notifier.Request();

        checks.Should().Be(0);
    }

    [Fact]
    public async Task A_failing_group_remove_or_add_keeps_the_target_state_and_retries_on_a_later_pass()
    {
        var clock = new ManualTimeProvider();
        var registry = new AdminConnectionRegistry();
        var grace = TimeSpan.FromSeconds(10);
        var timeout = TimeSpan.FromSeconds(2);
        var group = true;
        var removeFails = true;
        var addFails = true;
        AddConnection(registry, Guid.NewGuid(), "admin",
            () => removeFails ? Task.FromException(new InvalidOperationException()) : Task.Run(() => group = false),
            clock.GetUtcNow(),
            () => addFails ? Task.FromException(new InvalidOperationException()) : Task.Run(() => group = true));
        Func<Guid, CancellationToken, Task<IReadOnlySet<string>>> fails = (_, _) => Task.FromException<IReadOnlySet<string>>(new InvalidOperationException());
        Task Pass(Func<Guid, CancellationToken, Task<IReadOnlySet<string>>> check) =>
            registry.RecheckAsync(check, clock.GetUtcNow, grace, timeout, clock, CancellationToken.None);

        clock.Advance(grace + TimeSpan.FromSeconds(1));
        await Pass(fails);
        group.Should().BeTrue("the remove threw, so the connection is still in the group");
        removeFails = false;
        await Pass(fails);
        group.Should().BeFalse("the next pass retried the remove");

        await Pass((_, _) => Task.FromResult(Held(true)));
        group.Should().BeFalse("the add threw");
        addFails = false;
        await Pass(fails);
        group.Should().BeTrue("a failing check inside the grace still targets the group, so the add is retried");
    }

    [Fact]
    public async Task A_denied_connection_whose_remove_fails_is_removed_on_a_later_pass_without_another_check()
    {
        var clock = new ManualTimeProvider();
        var registry = new AdminConnectionRegistry();
        var removeFails = true;
        var removes = 0;
        AddConnection(registry, Guid.NewGuid(), "revoked",
            () => { removes++; return removeFails ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask; },
            clock.GetUtcNow());
        var checks = 0;
        Task<IReadOnlySet<string>> Denied() { checks++; return Task.FromResult(Held(false)); }
        Task Pass() => registry.RecheckAsync((_, _) => Denied(), clock.GetUtcNow, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2),
            clock, CancellationToken.None);

        await Pass();
        registry.Count.Should().Be(1);
        removeFails = false;
        await Pass();

        registry.Count.Should().Be(0);
        removes.Should().Be(2);
        checks.Should().Be(1, "a denial is final, so the retry does not ask again");
    }

    [Fact]
    public async Task Signals_during_a_running_recheck_coalesce_into_one_follow_up_pass()
    {
        var userId = Guid.NewGuid();
        var registry = new AdminConnectionRegistry();
        AddConnection(registry, userId, "local", () => Task.CompletedTask, DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlySet<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var lookup = Substitute.For<IAdminPermissionLookup>();
        lookup.GetHeldCodesAsync(userId, Arg.Any<CancellationToken>()).Returns(_ => Check());
        Task<IReadOnlySet<string>> Check()
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                return release.Task;
            }
            return Task.FromResult(Held(true));
        }
        using var provider = new ServiceCollection().AddScoped<IAdminPermissionLookup>(_ => lookup).BuildServiceProvider();
        var service = new AdminPermissionRevalidationService(registry, provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AdminPermissionRevalidationService>.Instance, TimeProvider.System,
            Options.Create(new AdminPermissionRevalidationOptions()), new TestNotifier());

        var running = service.RecheckAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await service.RecheckAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await service.RecheckAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        release.TrySetResult(Held(true));
        await running.WaitAsync(TimeSpan.FromSeconds(5));

        calls.Should().Be(2);
    }
}
