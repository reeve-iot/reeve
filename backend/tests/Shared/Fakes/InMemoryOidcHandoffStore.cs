using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Tests.Shared.Fakes;

public sealed class InMemoryOidcHandoffStore(ISystemClock systemClock) : IOidcHandoffStore
{
    private readonly ConcurrentDictionary<string, StoredHandoff> entries = new(StringComparer.Ordinal);

    public Task<string> IssueAsync(OidcHandoffTicket ticket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        cancellationToken.ThrowIfCancellationRequested();

        var now = systemClock.UtcNow;

        foreach (var pair in entries)
        {
            if (pair.Value.ExpiresAtUtc < now)
            {
                entries.TryRemove(pair.Key, out _);
            }
        }

        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        entries[token] = new StoredHandoff(ticket, now.Add(OidcHandoffDefaults.Ttl));
        return Task.FromResult(token);
    }

    public Task<OidcHandoffTicket> ResolveAndConsumeAsync(string handoffToken, string bindingVerifier, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handoffToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (!entries.TryRemove(handoffToken, out var stored))
        {
            throw new OidcHandoffInvalidException();
        }

        if (stored.ExpiresAtUtc < systemClock.UtcNow)
        {
            throw new OidcHandoffInvalidException();
        }

        if (!ChallengeBinding.Matches(bindingVerifier, stored.Ticket.BindingChallenge))
        {
            throw new OidcHandoffInvalidException();
        }

        return Task.FromResult(stored.Ticket);
    }

    private sealed record StoredHandoff(OidcHandoffTicket Ticket, DateTimeOffset ExpiresAtUtc);
}
