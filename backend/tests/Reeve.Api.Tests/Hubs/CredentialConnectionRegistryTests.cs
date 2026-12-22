using Reeve.Api.Hubs;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Reeve.Api.Tests.Hubs;

public sealed class CredentialConnectionRegistryTests
{
    [Theory]
    [InlineData(HubCredentialKind.Session)]
    [InlineData(HubCredentialKind.PersonalAccessToken)]
    public async Task Cluster_hint_aborts_only_the_matching_credential(HubCredentialKind kind)
    {
        Func<HubRevocationHint, CancellationToken, Task>? handler = null;
        var bus = Substitute.For<IClusterBus>();
        bus.Subscribe(Arg.Any<string>(), Arg.Do<Func<HubRevocationHint, CancellationToken, Task>>(value => handler = value), Arg.Any<Func<CancellationToken, Task>>())
            .Returns(Substitute.For<IDisposable>());
        var registry = new CredentialConnectionRegistry();
        var aborted = new List<string>();
        registry.Add("matching", new HubCredential(Guid.NewGuid(), kind, "credential-a"), () => aborted.Add("matching"), DateTimeOffset.UnixEpoch);
        registry.Add("other", new HubCredential(Guid.NewGuid(), kind, "credential-b"), () => aborted.Add("other"), DateTimeOffset.UnixEpoch);
        var listener = new HubCredentialRevocationListener(bus, registry, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<HubCredentialRevocationListener>.Instance);
        await listener.StartAsync(CancellationToken.None);

        await handler!(new HubRevocationHint(kind, "credential-a", null), CancellationToken.None);

        aborted.Should().Equal("matching");
    }

    [Fact]
    public async Task Bus_reconnect_runs_a_revalidation_pass()
    {
        Func<CancellationToken, Task>? reconcile = null;
        var bus = Substitute.For<IClusterBus>();
        bus.Subscribe(Arg.Any<string>(), Arg.Any<Func<HubRevocationHint, CancellationToken, Task>>(),
                Arg.Do<Func<CancellationToken, Task>>(callback => reconcile = callback))
            .Returns(Substitute.For<IDisposable>());
        var registry = new CredentialConnectionRegistry();
        var clock = new ManualTimeProvider();
        registry.Add("pat", new HubCredential(Guid.NewGuid(), HubCredentialKind.PersonalAccessToken, "pat"), () => { }, clock.GetUtcNow());
        var source = new FakeHubCredentialStateSource
        {
            Database = connections => Task.FromResult<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>(
                connections.ToDictionary(x => x.ConnectionId, _ => CredentialAuthorityVerdict.Valid))
        };
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(registry)
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IHubCredentialStateSource>(source)
            .Configure<HubCredentialRevalidationOptions>(options => options.Interval = TimeSpan.FromSeconds(30))
            .AddScoped<HubCredentialRevalidationService>()
            .BuildServiceProvider();
        var listener = new HubCredentialRevocationListener(bus, registry,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HubCredentialRevocationListener>.Instance);

        await listener.StartAsync(CancellationToken.None);
        await reconcile!(CancellationToken.None);

        source.DatabaseReadCount.Should().Be(1);
    }

    [Fact]
    public async Task Revocation_notifier_aborts_local_connection_before_cluster_publish()
    {
        var registry = new CredentialConnectionRegistry();
        var aborted = false;
        var rawSessionId = "local-session-id";
        var fingerprint = SessionCredentialFingerprint.Create(rawSessionId);
        registry.Add("local", new HubCredential(Guid.NewGuid(), HubCredentialKind.Session, fingerprint), () => aborted = true, DateTimeOffset.UnixEpoch,
            sessionStoreId: rawSessionId);
        var bus = Substitute.For<IClusterBus>();
        bus.PublishAsync(Arg.Any<string>(), Arg.Any<HubRevocationHint>(), Arg.Any<CancellationToken>())
            .Returns(_ => { aborted.Should().BeTrue(); return Task.CompletedTask; });
        var notifier = new HubCredentialRevocationNotifier(bus, registry);

        await notifier.RevokeCredentialAsync(HubCredentialKind.Session, rawSessionId);

        aborted.Should().BeTrue();
        await bus.Received(1).PublishAsync(ClusterChannels.HubCredentialRevoked,
            Arg.Is<HubRevocationHint>(hint => hint.Kind == HubCredentialKind.Session && hint.CredentialId == fingerprint), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Revocation_aborts_only_connections_for_the_credential_and_disconnect_removes_entry()
    {
        var registry = new CredentialConnectionRegistry();
        var revoked = new List<string>();
        var sessionId = "session-a";
        var userId = Guid.NewGuid();
        registry.Add("one", new HubCredential(userId, HubCredentialKind.Session, sessionId), () => revoked.Add("one"), DateTimeOffset.UnixEpoch);
        registry.Add("two", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, "pat-a"), () => revoked.Add("two"), DateTimeOffset.UnixEpoch);
        registry.Add("three", new HubCredential(Guid.NewGuid(), HubCredentialKind.Session, "session-b"), () => revoked.Add("three"), DateTimeOffset.UnixEpoch, sessionStoreId: "session-b");

        registry.AbortCredential(HubCredentialKind.Session, sessionId);

        revoked.Should().Equal("one");
        registry.Remove("one");
        registry.ConnectionCount.Should().Be(2);
    }

    [Fact]
    public async Task Backstop_aborts_revoked_connections_on_tick()
    {
        var registry = new CredentialConnectionRegistry();
        var aborted = false;
        registry.Add("one", new HubCredential(Guid.NewGuid(), HubCredentialKind.PersonalAccessToken, "pat-a"), () => aborted = true, DateTimeOffset.UnixEpoch);
        var source = new FakeHubCredentialStateSource { Database = _ => Task.FromResult<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>(new Dictionary<string, CredentialAuthorityVerdict> { ["one"] = CredentialAuthorityVerdict.Revoked }) };
        var service = new HubCredentialRevalidationService(registry, source, Microsoft.Extensions.Options.Options.Create(new HubCredentialRevalidationOptions { Interval = TimeSpan.FromSeconds(30) }), new ManualTimeProvider(), Microsoft.Extensions.Logging.Abstractions.NullLogger<HubCredentialRevalidationService>.Instance);
        await service.RunTickAsync();

        aborted.Should().BeTrue();
    }

    [Fact]
    public async Task Backstop_aborts_only_after_a_credential_remains_unverified_for_two_intervals()
    {
        var registry = new CredentialConnectionRegistry();
        var firstAbortCount = 0;
        var recoveredAborted = false;
        var userId = Guid.NewGuid();
        var clock = new ManualTimeProvider();
        registry.Add("first", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, Guid.NewGuid().ToString()), () => firstAbortCount++, clock.GetUtcNow());
        var source = new FakeHubCredentialStateSource { ThrowDatabase = true };
        var service = new HubCredentialRevalidationService(registry, source, Microsoft.Extensions.Options.Options.Create(new HubCredentialRevalidationOptions { Interval = TimeSpan.FromSeconds(30) }), clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<HubCredentialRevalidationService>.Instance);

        await service.RunTickAsync();
        firstAbortCount.Should().Be(0);
        clock.Advance(TimeSpan.FromSeconds(67));
        await service.RunTickAsync();

        firstAbortCount.Should().Be(1);
        registry.Add("recovered", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, Guid.NewGuid().ToString()), () => recoveredAborted = true, clock.GetUtcNow());
        source.ThrowDatabase = false;
        source.Database = connections => Task.FromResult<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>(connections.ToDictionary(x => x.ConnectionId, _ => CredentialAuthorityVerdict.Valid));
        await service.RunTickAsync();
        firstAbortCount.Should().Be(1);
        recoveredAborted.Should().BeFalse();
    }

    [Fact]
    public async Task Redis_outage_affects_only_session_credentials()
    {
        var clock = new ManualTimeProvider();
        var registry = new CredentialConnectionRegistry();
        var userId = Guid.NewGuid();
        var sessionAborted = false;
        var patAborted = false;
        var fingerprint = SessionCredentialFingerprint.Create("plain-session-id");
        registry.Add("session", new HubCredential(userId, HubCredentialKind.Session, fingerprint), () => sessionAborted = true, clock.GetUtcNow(), "plain-session-id");
        registry.Add("pat", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, Guid.NewGuid().ToString()), () => patAborted = true, clock.GetUtcNow());
        var source = new FakeHubCredentialStateSource
        {
            ThrowSessions = true,
            Database = connections => Task.FromResult<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>(connections.ToDictionary(x => x.ConnectionId, _ => CredentialAuthorityVerdict.Valid))
        };
        var service = new HubCredentialRevalidationService(registry, source,
            Microsoft.Extensions.Options.Options.Create(new HubCredentialRevalidationOptions { Interval = TimeSpan.FromSeconds(30) }),
            clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<HubCredentialRevalidationService>.Instance);

        await service.RunTickAsync();
        patAborted.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(67));
        await service.RunTickAsync();

        sessionAborted.Should().BeTrue();
        patAborted.Should().BeFalse();
    }

    [Fact]
    public void User_revocation_aborts_every_credential_for_that_user()
    {
        var registry = new CredentialConnectionRegistry();
        var aborted = 0;
        var userId = Guid.NewGuid();
        registry.Add("one", new HubCredential(userId, HubCredentialKind.Session, "session"), () => aborted++, DateTimeOffset.UnixEpoch);
        registry.Add("two", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, "pat"), () => aborted++, DateTimeOffset.UnixEpoch);

        registry.AbortUser(userId);

        aborted.Should().Be(2);
    }

    [Theory]
    [InlineData(HubCredentialKind.Session)]
    [InlineData(HubCredentialKind.PersonalAccessToken)]
    public async Task A_throwing_abort_neither_spares_the_users_other_connections_nor_skips_the_cluster_publish(HubCredentialKind kind)
    {
        var registry = new CredentialConnectionRegistry();
        var userId = Guid.NewGuid();
        var aborted = new List<string>();
        registry.Add("first", new HubCredential(userId, kind, "credential-a"), () => throw new ObjectDisposedException("HttpContext"), DateTimeOffset.UnixEpoch);
        registry.Add("second", new HubCredential(userId, kind, "credential-b"), () => aborted.Add("second"), DateTimeOffset.UnixEpoch);
        registry.Add("third", new HubCredential(userId, kind, "credential-c"), () => aborted.Add("third"), DateTimeOffset.UnixEpoch);
        var bus = Substitute.For<IClusterBus>();
        var notifier = new HubCredentialRevocationNotifier(bus, registry);

        await notifier.RevokeUserAsync(userId);

        aborted.Should().BeEquivalentTo("second", "third");
        await bus.Received(1).PublishAsync(ClusterChannels.HubCredentialRevoked,
            Arg.Is<HubRevocationHint>(hint => hint.UserId == userId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Apply_user_hint_aborts_all_credentials_for_only_that_user()
    {
        var registry = new CredentialConnectionRegistry();
        var targetUser = Guid.NewGuid();
        var otherUser = Guid.NewGuid();
        var aborted = new List<string>();
        registry.Add("target-session", new HubCredential(targetUser, HubCredentialKind.Session, "session-fp"), () => aborted.Add("target-session"), DateTimeOffset.UnixEpoch);
        registry.Add("target-pat", new HubCredential(targetUser, HubCredentialKind.PersonalAccessToken, "pat-id"), () => aborted.Add("target-pat"), DateTimeOffset.UnixEpoch);
        registry.Add("other-session", new HubCredential(otherUser, HubCredentialKind.Session, "other-fp"), () => aborted.Add("other-session"), DateTimeOffset.UnixEpoch);
        registry.Add("other-pat", new HubCredential(otherUser, HubCredentialKind.PersonalAccessToken, "other-pat"), () => aborted.Add("other-pat"), DateTimeOffset.UnixEpoch);

        registry.Apply(new HubRevocationHint(null, null, targetUser));

        aborted.Should().BeEquivalentTo("target-session", "target-pat");
    }

    [Fact]
    public void Apply_batch_hint_aborts_only_listed_credentials_of_the_given_kind()
    {
        var registry = new CredentialConnectionRegistry();
        var userId = Guid.NewGuid();
        var aborted = new List<string>();
        registry.Add("session-a", new HubCredential(userId, HubCredentialKind.Session, "same-id"), () => aborted.Add("session-a"), DateTimeOffset.UnixEpoch);
        registry.Add("pat-a", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, "same-id"), () => aborted.Add("pat-a"), DateTimeOffset.UnixEpoch);
        registry.Add("session-b", new HubCredential(userId, HubCredentialKind.Session, "other-id"), () => aborted.Add("session-b"), DateTimeOffset.UnixEpoch);
        registry.Add("session-c", new HubCredential(userId, HubCredentialKind.Session, "listed-too"), () => aborted.Add("session-c"), DateTimeOffset.UnixEpoch);

        registry.Apply(new HubRevocationHint(HubCredentialKind.Session, null, null, ["same-id", "listed-too"]));

        aborted.Should().BeEquivalentTo("session-a", "session-c");
    }

    [Fact]
    public async Task Backstop_keeps_an_unreadable_session_on_first_tick_then_aborts_after_two_intervals()
    {
        var registry = new CredentialConnectionRegistry();
        var userId = Guid.NewGuid();
        var aborted = false;
        var clock = new ManualTimeProvider();
        var fingerprint = SessionCredentialFingerprint.Create("unreadable-session");
        registry.Add("session", new HubCredential(userId, HubCredentialKind.Session, fingerprint), () => aborted = true,
            clock.GetUtcNow(), "unreadable-session");
        var source = new FakeHubCredentialStateSource
        {
            SessionResult = new SessionReadResult(new Dictionary<string, StoredSession>(), new HashSet<string>(["unreadable-session"])),
            Database = connections => Task.FromResult<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>(
                connections.ToDictionary(x => x.ConnectionId, _ => CredentialAuthorityVerdict.Valid))
        };
        var service = new HubCredentialRevalidationService(registry, source,
            Microsoft.Extensions.Options.Options.Create(new HubCredentialRevalidationOptions { Interval = TimeSpan.FromSeconds(30) }),
            clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<HubCredentialRevalidationService>.Instance);

        await service.RunTickAsync();

        aborted.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(67));
        await service.RunTickAsync();

        aborted.Should().BeTrue();
    }

    [Fact]
    public async Task Backstop_aborts_a_session_record_owned_by_another_user()
    {
        var registry = new CredentialConnectionRegistry();
        var userId = Guid.NewGuid();
        var aborted = false;
        var rawSessionId = "another-users-session";
        registry.Add("session", new HubCredential(userId, HubCredentialKind.Session,
            SessionCredentialFingerprint.Create(rawSessionId)), () => aborted = true, DateTimeOffset.UnixEpoch, sessionStoreId: rawSessionId);
        var source = new FakeHubCredentialStateSource
        {
            SessionResult = new SessionReadResult(
                new Dictionary<string, StoredSession>
                {
                    [rawSessionId] = new StoredSession(Guid.NewGuid(), "user", DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue)
                }, new HashSet<string>()),
            Database = connections => Task.FromResult<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>(
                connections.ToDictionary(x => x.ConnectionId, _ => CredentialAuthorityVerdict.Valid))
        };
        var service = new HubCredentialRevalidationService(registry, source,
            Microsoft.Extensions.Options.Options.Create(new HubCredentialRevalidationOptions { Interval = TimeSpan.FromSeconds(30) }),
            new ManualTimeProvider(), Microsoft.Extensions.Logging.Abstractions.NullLogger<HubCredentialRevalidationService>.Instance);

        await service.RunTickAsync();

        aborted.Should().BeTrue();
    }

    [Fact]
    public async Task Postgres_outage_ages_pat_but_keeps_sessions_verified_from_redis()
    {
        var registry = new CredentialConnectionRegistry();
        var clock = new ManualTimeProvider();
        var userId = Guid.NewGuid();
        var sessionAborted = false;
        var patAborted = false;
        var rawSessionId = "live-session";
        registry.Add("session", new HubCredential(userId, HubCredentialKind.Session,
            SessionCredentialFingerprint.Create(rawSessionId)), () => sessionAborted = true, clock.GetUtcNow(), rawSessionId);
        registry.Add("pat", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, "pat-id"),
            () => patAborted = true, clock.GetUtcNow());
        var source = new FakeHubCredentialStateSource
        {
            SessionResult = new SessionReadResult(
                new Dictionary<string, StoredSession> { [rawSessionId] = new StoredSession(userId, "user", DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue) },
                new HashSet<string>()),
            ThrowDatabase = true
        };
        var service = CreateRevalidationService(registry, source, clock);

        await service.RunTickAsync();
        clock.Advance(TimeSpan.FromSeconds(90));
        await service.RunTickAsync();

        sessionAborted.Should().BeFalse();
        patAborted.Should().BeTrue();
    }

    [Fact]
    public async Task Redis_outage_ages_sessions_but_keeps_pats_verified_from_postgres()
    {
        var registry = new CredentialConnectionRegistry();
        var clock = new ManualTimeProvider();
        var userId = Guid.NewGuid();
        var sessionAborted = false;
        var patAborted = false;
        var rawSessionId = "session-during-redis-outage";
        registry.Add("session", new HubCredential(userId, HubCredentialKind.Session,
            SessionCredentialFingerprint.Create(rawSessionId)), () => sessionAborted = true, clock.GetUtcNow(), rawSessionId);
        registry.Add("pat", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, "valid-pat"),
            () => patAborted = true, clock.GetUtcNow());
        var source = new FakeHubCredentialStateSource
        {
            ThrowSessions = true,
            Database = connections => Task.FromResult<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>(
                connections.ToDictionary(x => x.ConnectionId, _ => CredentialAuthorityVerdict.Valid))
        };
        var service = CreateRevalidationService(registry, source, clock);

        await service.RunTickAsync();
        clock.Advance(TimeSpan.FromSeconds(90));
        await service.RunTickAsync();

        sessionAborted.Should().BeTrue();
        patAborted.Should().BeFalse();
    }

    [Fact]
    public async Task Session_read_failure_log_does_not_include_the_raw_session_id()
    {
        var registry = new CredentialConnectionRegistry();
        var clock = new ManualTimeProvider();
        var userId = Guid.NewGuid();
        const string rawSessionId = "raw-session-bearer-secret";
        registry.Add("session", new HubCredential(userId, HubCredentialKind.Session,
            SessionCredentialFingerprint.Create(rawSessionId)), () => { }, clock.GetUtcNow(), rawSessionId);
        var source = new FakeHubCredentialStateSource
        {
            ThrowSessions = true,
            SessionException = new InvalidOperationException($"Timeout awaiting response for GET reeve:session:{rawSessionId}")
        };
        var logger = new CapturingLogger<HubCredentialRevalidationService>();
        var service = new HubCredentialRevalidationService(registry, source,
            Microsoft.Extensions.Options.Options.Create(new HubCredentialRevalidationOptions { Interval = TimeSpan.FromSeconds(30) }),
            clock, logger);

        await service.RunTickAsync();

        logger.Entries.Should().NotBeEmpty();
        logger.Entries.Should().NotContain(entry => entry.Contains(rawSessionId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disabled_user_in_postgres_revokes_session_even_when_redis_record_is_valid()
    {
        var registry = new CredentialConnectionRegistry();
        var clock = new ManualTimeProvider();
        var userId = Guid.NewGuid();
        var aborted = false;
        var rawSessionId = "redis-live-but-user-disabled";
        registry.Add("session", new HubCredential(userId, HubCredentialKind.Session,
            SessionCredentialFingerprint.Create(rawSessionId)), () => aborted = true, clock.GetUtcNow(), rawSessionId);
        var source = new FakeHubCredentialStateSource
        {
            SessionResult = new SessionReadResult(
                new Dictionary<string, StoredSession> { [rawSessionId] = new StoredSession(userId, "user", DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue) },
                new HashSet<string>()),
            Database = connections => Task.FromResult<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>(
                connections.ToDictionary(x => x.ConnectionId, _ => CredentialAuthorityVerdict.Revoked))
        };
        var service = CreateRevalidationService(registry, source, clock);

        await service.RunTickAsync();

        aborted.Should().BeTrue();
    }

    private static HubCredentialRevalidationService CreateRevalidationService(
        CredentialConnectionRegistry registry, IHubCredentialStateSource source, TimeProvider clock) =>
        new(registry, source,
            Microsoft.Extensions.Options.Options.Create(new HubCredentialRevalidationOptions { Interval = TimeSpan.FromSeconds(30) }),
            clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<HubCredentialRevalidationService>.Instance);
}

internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan amount) => now += amount;
}

internal sealed class FakeHubCredentialStateSource : IHubCredentialStateSource
{
    public bool ThrowDatabase { get; set; }
    public bool ThrowSessions { get; set; }
    public Exception? SessionException { get; set; }
    public int DatabaseReadCount { get; private set; }
    public SessionReadResult SessionResult { get; set; } = new(new Dictionary<string, StoredSession>(), new HashSet<string>());
    public Func<IReadOnlyList<(string ConnectionId, HubCredential Credential)>, Task<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>> Database { get; set; } = _ => Task.FromResult<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>(new Dictionary<string, CredentialAuthorityVerdict>());
    public Task<SessionReadResult> ReadSessionsAsync(IReadOnlyCollection<string> fingerprints, CancellationToken cancellationToken) =>
        ThrowSessions ? Task.FromException<SessionReadResult>(SessionException ?? new InvalidOperationException("Redis unavailable"))
            : Task.FromResult(SessionResult);
    public Task<IReadOnlyDictionary<string, CredentialAuthorityVerdict>> ReadDatabaseAsync(IReadOnlyList<(string ConnectionId, HubCredential Credential)> connections, CancellationToken cancellationToken)
    {
        DatabaseReadCount++;
        if (ThrowDatabase) return Task.FromException<IReadOnlyDictionary<string, CredentialAuthorityVerdict>>(new InvalidOperationException("authority unavailable"));
        return Database(connections);
    }
}

internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        Entries.Add(exception is null ? formatter(state, null) : $"{formatter(state, exception)} {exception}");
}
