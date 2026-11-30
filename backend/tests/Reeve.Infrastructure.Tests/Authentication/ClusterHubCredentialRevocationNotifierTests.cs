using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class ClusterHubCredentialRevocationNotifierTests
{
    [Fact]
    public async Task Published_hints_fingerprint_session_ids_but_preserve_pat_ids()
    {
        var bus = new CapturingClusterBus();
        var notifier = new ClusterHubCredentialRevocationNotifier(bus);
        const string sessionId = "raw-session-secret";
        const string patId = "pat-id";
        var sessionIds = new[] { "raw-session-a", "raw-session-b" };
        var patIds = new[] { "pat-a", "pat-b" };

        await notifier.RevokeCredentialAsync(HubCredentialKind.Session, sessionId);
        await notifier.RevokeCredentialsAsync(HubCredentialKind.Session, sessionIds);
        await notifier.RevokeCredentialAsync(HubCredentialKind.PersonalAccessToken, patId);
        await notifier.RevokeCredentialsAsync(HubCredentialKind.PersonalAccessToken, patIds);

        var hints = bus.Messages.Select(message => message.Payload).Cast<HubRevocationHint>().ToArray();
        hints[0].CredentialId.Should().Be(SessionCredentialFingerprint.Create(sessionId));
        hints[0].CredentialId.Should().NotBe(sessionId);
        hints[1].CredentialIds.Should().Equal(sessionIds.Select(SessionCredentialFingerprint.Create));
        hints[1].CredentialIds.Should().NotContain(sessionIds);
        hints[2].CredentialId.Should().Be(patId);
        hints[3].CredentialIds.Should().Equal(patIds);
    }

    private sealed class CapturingClusterBus : IClusterBus
    {
        public List<(string Channel, object Payload)> Messages { get; } = [];

        public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
        {
            Messages.Add((channel, payload!));
            return Task.CompletedTask;
        }

        public Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
        {
            Messages.Add((channel, payload!));
            return Task.FromResult(0L);
        }

        public IDisposable Subscribe<T>(string channel, Func<T, CancellationToken, Task> handler,
            Func<CancellationToken, Task>? onReconcile = null) => EmptyDisposable.Instance;

        private sealed class EmptyDisposable : IDisposable
        {
            public static EmptyDisposable Instance { get; } = new();
            public void Dispose() { }
        }
    }
}
