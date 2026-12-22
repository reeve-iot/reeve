using Reeve.Api.Hubs;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Microsoft.Extensions.DependencyInjection;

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
        registry.Add("matching", new HubCredential(Guid.NewGuid(), kind, "credential-a"), () => aborted.Add("matching"));
        registry.Add("other", new HubCredential(Guid.NewGuid(), kind, "credential-b"), () => aborted.Add("other"));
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
        registry.Add("pat", new HubCredential(Guid.NewGuid(), HubCredentialKind.PersonalAccessToken, "pat"), () => { });
        var source = new FakeHubCredentialStateSource();
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(registry)
            .AddSingleton<IHubCredentialStateSource>(source)
            .AddScoped<HubCredentialRevalidationService>()
            .BuildServiceProvider();
        var listener = new HubCredentialRevocationListener(bus, registry,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HubCredentialRevocationListener>.Instance);

        await listener.StartAsync(CancellationToken.None);
        await reconcile!(CancellationToken.None);

        source.ReadCount.Should().Be(1);
    }

    [Fact]
    public async Task Revocation_notifier_aborts_local_connection_before_cluster_publish()
    {
        var registry = new CredentialConnectionRegistry();
        var aborted = false;
        var rawSessionId = "local-session-id";
        var fingerprint = SessionCredentialFingerprint.Create(rawSessionId);
        registry.Add("local", new HubCredential(Guid.NewGuid(), HubCredentialKind.Session, fingerprint), () => aborted = true);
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
        registry.Add("one", new HubCredential(userId, HubCredentialKind.Session, sessionId), () => revoked.Add("one"));
        registry.Add("two", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, "pat-a"), () => revoked.Add("two"));
        registry.Add("three", new HubCredential(Guid.NewGuid(), HubCredentialKind.Session, "session-b"), () => revoked.Add("three"));

        registry.AbortCredential(HubCredentialKind.Session, sessionId);

        revoked.Should().Equal("one");
        registry.Remove("one");
        registry.ConnectionCount.Should().Be(2);
    }

    [Fact]
    public void User_revocation_aborts_every_credential_for_that_user()
    {
        var registry = new CredentialConnectionRegistry();
        var aborted = 0;
        var userId = Guid.NewGuid();
        registry.Add("one", new HubCredential(userId, HubCredentialKind.Session, "session"), () => aborted++);
        registry.Add("two", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, "pat"), () => aborted++);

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
        registry.Add("first", new HubCredential(userId, kind, "credential-a"), () => throw new ObjectDisposedException("HttpContext"));
        registry.Add("second", new HubCredential(userId, kind, "credential-b"), () => aborted.Add("second"));
        registry.Add("third", new HubCredential(userId, kind, "credential-c"), () => aborted.Add("third"));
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
        registry.Add("target-session", new HubCredential(targetUser, HubCredentialKind.Session, "session-fp"), () => aborted.Add("target-session"));
        registry.Add("target-pat", new HubCredential(targetUser, HubCredentialKind.PersonalAccessToken, "pat-id"), () => aborted.Add("target-pat"));
        registry.Add("other-session", new HubCredential(otherUser, HubCredentialKind.Session, "other-fp"), () => aborted.Add("other-session"));
        registry.Add("other-pat", new HubCredential(otherUser, HubCredentialKind.PersonalAccessToken, "other-pat"), () => aborted.Add("other-pat"));

        registry.Apply(new HubRevocationHint(null, null, targetUser));

        aborted.Should().BeEquivalentTo("target-session", "target-pat");
    }

    [Fact]
    public void Apply_batch_hint_aborts_only_listed_credentials_of_the_given_kind()
    {
        var registry = new CredentialConnectionRegistry();
        var userId = Guid.NewGuid();
        var aborted = new List<string>();
        registry.Add("session-a", new HubCredential(userId, HubCredentialKind.Session, "same-id"), () => aborted.Add("session-a"));
        registry.Add("pat-a", new HubCredential(userId, HubCredentialKind.PersonalAccessToken, "same-id"), () => aborted.Add("pat-a"));
        registry.Add("session-b", new HubCredential(userId, HubCredentialKind.Session, "other-id"), () => aborted.Add("session-b"));
        registry.Add("session-c", new HubCredential(userId, HubCredentialKind.Session, "listed-too"), () => aborted.Add("session-c"));

        registry.Apply(new HubRevocationHint(HubCredentialKind.Session, null, null, ["same-id", "listed-too"]));

        aborted.Should().BeEquivalentTo("session-a", "session-c");
    }

    [Fact]
    public async Task Revoked_credentials_of_both_kinds_are_published_and_session_ids_only_as_fingerprints()
    {
        var hints = new List<HubRevocationHint>();
        var bus = Substitute.For<IClusterBus>();
        bus.PublishAsync(Arg.Any<string>(), Arg.Do<HubRevocationHint>(hints.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var notifier = new HubCredentialRevocationNotifier(bus, new CredentialConnectionRegistry());
        string[] sessionIds = ["raw-session-a", "raw-session-b"];
        string[] tokenIds = ["token-a", "token-b"];

        await notifier.RevokeCredentialsAsync(HubCredentialKind.Session, sessionIds);
        await notifier.RevokeCredentialAsync(HubCredentialKind.PersonalAccessToken, "token");
        await notifier.RevokeCredentialsAsync(HubCredentialKind.PersonalAccessToken, tokenIds);

        hints[0].CredentialIds.Should().Equal(sessionIds.Select(SessionCredentialFingerprint.Create)).And.NotContain(sessionIds);
        hints[1].CredentialId.Should().Be("token");
        hints[2].CredentialIds.Should().Equal(tokenIds);
    }
}
