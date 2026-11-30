using System.Security.Claims;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts;
using Reeve.Api.Hubs;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authorization;

namespace Reeve.Api.Tests.Hubs;

public sealed class CredentialTrackingHubFilterTests
{
    [Fact]
    public async Task Connect_records_session_and_disconnect_removes_it()
    {
        var registry = new CredentialConnectionRegistry();
        var clock = new ManualTimeProvider();
        clock.Advance(TimeSpan.FromHours(7));
        var filter = new CredentialTrackingHubFilter(registry, clock, NullLogger<CredentialTrackingHubFilter>.Instance);
        var userId = Guid.NewGuid();
        var context = LifetimeContext("session-connection", new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(CredentialTrackingHubFilter.SessionIdClaim, "cookie-secret")], "test")));

        await filter.OnConnectedAsync(context, _ => Task.CompletedTask);
        registry.Snapshot().Should().ContainSingle().Which.Should().Match<(string ConnectionId, HubCredential Credential, string? SessionStoreId)>(entry => entry.Credential == new HubCredential(userId, HubCredentialKind.Session, SessionCredentialFingerprint.Create("cookie-secret")) && entry.SessionStoreId == "cookie-secret");
        registry.LastVerifiedAt("session-connection").Should().Be(clock.GetUtcNow());
        await filter.OnDisconnectedAsync(context, null, (_, _) => Task.CompletedTask);
        registry.ConnectionCount.Should().Be(0);
    }

    [Fact]
    public async Task Connect_records_pat_and_failed_next_removes_the_entry()
    {
        var registry = new CredentialConnectionRegistry();
        var filter = new CredentialTrackingHubFilter(registry, TimeProvider.System, NullLogger<CredentialTrackingHubFilter>.Instance);
        var userId = Guid.NewGuid();
        var patId = Guid.NewGuid();
        var context = LifetimeContext("pat-connection", new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(PatScopeClaims.TokenIdClaim, patId.ToString()) }, "test")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => filter.OnConnectedAsync(context, _ =>
        {
            registry.Snapshot().Should().ContainSingle().Which.Credential.Should().Be(new HubCredential(userId, HubCredentialKind.PersonalAccessToken, patId.ToString()));
            throw new InvalidOperationException();
        }));

        registry.ConnectionCount.Should().Be(0);
    }

    [Fact]
    public async Task Unauthenticated_or_unrecognised_principal_is_not_added()
    {
        var registry = new CredentialConnectionRegistry();
        var filter = new CredentialTrackingHubFilter(registry, TimeProvider.System, NullLogger<CredentialTrackingHubFilter>.Instance);
        await filter.OnConnectedAsync(LifetimeContext("unknown", new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "future-scheme"))), _ => Task.CompletedTask);
        registry.ConnectionCount.Should().Be(0);
    }

    [Fact]
    public void Production_hub_options_include_the_tracking_filter()
    {
        var services = new ServiceCollection().AddHubCredentialTracking();
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HubOptions>>().Value;
        ((System.Collections.IEnumerable)typeof(HubOptions)
            .GetProperty("HubFilters", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(options)!)
            .Cast<object>().Should().ContainSingle();
    }

    [Fact]
    public async Task Hosted_scheduler_revalidates_on_each_fake_timer_tick()
    {
        var clock = new AdvancingTimeProvider();
        var registry = new CredentialConnectionRegistry();
        registry.Add("pat", new HubCredential(Guid.NewGuid(), HubCredentialKind.PersonalAccessToken, Guid.NewGuid().ToString()), () => { }, clock.GetUtcNow());
        var source = new TickStateSource();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(registry);
        services.AddSingleton<IHubCredentialStateSource>(source);
        services.Configure<HubCredentialRevalidationOptions>(options => options.Interval = TimeSpan.FromSeconds(30));
        services.AddScoped<HubCredentialRevalidationService>();
        services.AddSingleton<HubCredentialRevalidationHostedService>();
        using var provider = services.BuildServiceProvider();
        var hosted = provider.GetRequiredService<HubCredentialRevalidationHostedService>();
        await hosted.StartAsync(CancellationToken.None);

        await clock.FirstTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Yield();
        clock.Advance(TimeSpan.FromSeconds(30));
        await source.FirstTick.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await clock.SecondTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(3));
        clock.Advance(TimeSpan.FromSeconds(30));
        await source.TwoTicks.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await hosted.StopAsync(CancellationToken.None);
        source.ReadCount.Should().BeGreaterThanOrEqualTo(2);
    }

    private static HubLifetimeContext LifetimeContext(string id, ClaimsPrincipal principal)
    {
        var context = new FakeHubCallerContext(id, principal);
        return new HubLifetimeContext(context, new ServiceCollection().BuildServiceProvider(), new TestHub());
    }

    private sealed class TestHub : Hub { public override Task OnConnectedAsync() => Task.CompletedTask; }

    private sealed class FakeHubCallerContext(string connectionId, ClaimsPrincipal principal) : HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => principal.FindFirstValue(ClaimTypes.NameIdentifier);
        public override ClaimsPrincipal? User => principal;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public bool Aborted { get; private set; }
        public override void Abort() => Aborted = true;
    }

    private sealed class TickStateSource : IHubCredentialStateSource
    {
        public int ReadCount { get; private set; }
        public TaskCompletionSource FirstTick { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TwoTicks { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<SessionReadResult> ReadSessionsAsync(IReadOnlyCollection<string> fingerprints, CancellationToken cancellationToken) =>
            Task.FromResult(new SessionReadResult(new Dictionary<string, StoredSession>(), new HashSet<string>()));
        public Task<IReadOnlyDictionary<string, CredentialAuthorityVerdict>> ReadDatabaseAsync(IReadOnlyList<(string ConnectionId, HubCredential Credential)> connections, CancellationToken cancellationToken)
        {
            if (++ReadCount == 1) FirstTick.TrySetResult();
            if (ReadCount >= 2) TwoTicks.TrySetResult();
            return Task.FromResult<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>(connections.ToDictionary(x => x.ConnectionId, _ => CredentialAuthorityVerdict.Valid));
        }
    }

    private sealed class AdvancingTimeProvider : TimeProvider
    {
        private readonly List<AdvancingTimer> timers = [];
        private readonly List<Action> callbacks = [];
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => now.UtcTicks;
        public TaskCompletionSource SecondTimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstTimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callbacks.Add(() => callback(state));
            var timer = new AdvancingTimer();
            timers.Add(timer);
            if (timers.Count == 1) FirstTimerCreated.TrySetResult();
            if (timers.Count == 2) SecondTimerCreated.TrySetResult();
            return timer;
        }
        public void Advance(TimeSpan duration)
        {
            now += duration;
            foreach (var callback in callbacks.ToArray()) callback();
        }
        private sealed class AdvancingTimer : ITimer
        {
            private bool disposed;
            public bool Change(TimeSpan newDueTime, TimeSpan newPeriod) => !disposed;
            public void Dispose() => disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
