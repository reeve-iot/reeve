using System.Collections.Concurrent;
using Reeve.Infrastructure.Authentication.OneTime;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

internal sealed class InMemoryOneTimeTokens : IOneTimeTokens
{
    private readonly ConcurrentDictionary<(string Purpose, string Token), byte[]> payloads = new();

    public ConcurrentQueue<TimeSpan> Lifetimes { get; } = new();

    public Task PutAsync(string purpose, string token, byte[] payload, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        payloads[(purpose, token)] = payload;
        Lifetimes.Enqueue(lifetime);
        return Task.CompletedTask;
    }

    public Task<byte[]?> PeekAsync(string purpose, string token, CancellationToken cancellationToken = default) =>
        Task.FromResult(payloads.GetValueOrDefault((purpose, token)));

    public Task<byte[]?> TakeAsync(string purpose, string token, CancellationToken cancellationToken = default) =>
        Task.FromResult(payloads.TryRemove((purpose, token), out var payload) ? payload : null);

    public Task<OneTimeAttempt?> AttemptAsync(string purpose, string token, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
