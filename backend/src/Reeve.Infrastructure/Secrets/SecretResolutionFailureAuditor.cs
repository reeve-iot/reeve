using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Auditing;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Auditing;

namespace Reeve.Infrastructure.Secrets;

public interface ISecretResolutionFailureAuditor
{
    long BeginProviderAttempt(string reference);
    SecretResolutionFailureAudit? RecordProviderFailure(string reference, SecretProviderFailureKind kind, long attempt);
    Task WriteProviderFailureAuditAsync(SecretResolutionFailureAudit audit, CancellationToken cancellationToken);
    void RecordProviderSuccess(string reference, long attempt);
}

public sealed record SecretResolutionFailureAudit(string Reference, SecretProviderFailureKind Kind, long Episode);

public sealed class SecretResolutionFailureAuditor(IServiceScopeFactory scopes) : ISecretResolutionFailureAuditor
{
    private readonly object stateLock = new();
    private readonly Dictionary<string, State> states = new(StringComparer.Ordinal);

    public long BeginProviderAttempt(string reference)
    {
        lock (stateLock)
        {
            var state = GetState(reference);
            return ++state.NextAttempt;
        }
    }

    public SecretResolutionFailureAudit? RecordProviderFailure(string reference, SecretProviderFailureKind kind, long attempt)
    {
        lock (stateLock)
        {
            var state = GetState(reference);
            if (attempt < state.LastCompletedAttempt) return null;
            state.LastCompletedAttempt = attempt;
            if (state.Episode is null)
                state.Episode = new Episode(attempt) { Pending = true };
            else if (state.Episode.Audited || state.Episode.Pending)
                return null;
            else
                state.Episode.Pending = true;
            return new SecretResolutionFailureAudit(reference, kind, state.Episode.Sequence);
        }
    }

    public async Task WriteProviderFailureAuditAsync(SecretResolutionFailureAudit audit, CancellationToken cancellationToken)
    {
        var written = false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var auditWriter = scope.ServiceProvider.GetRequiredService<IAuditWriteConfirmation>();
            written = await auditWriter.TryWriteAsync(new AuditEntry(null, "secrets.resolve_failed", "SecretReference", null,
                new { reference = audit.Reference, failure = audit.Kind.ToString() }), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { }

        lock (stateLock)
        {
            var state = GetState(audit.Reference);
            if (state.Episode?.Sequence != audit.Episode) return;
            state.Episode.Pending = false;
            state.Episode.Audited = written;
        }
    }

    public void RecordProviderSuccess(string reference, long attempt)
    {
        lock (stateLock)
        {
            var state = GetState(reference);
            if (attempt < state.LastCompletedAttempt) return;
            state.LastCompletedAttempt = attempt;
            if (state.Episode is { } episode && attempt >= episode.Sequence) state.Episode = null;
        }
    }

    private State GetState(string reference)
    {
        if (states.TryGetValue(reference, out var state)) return state;
        state = new State();
        states.Add(reference, state);
        return state;
    }

    private sealed class State
    {
        public long NextAttempt { get; set; }
        public long LastCompletedAttempt { get; set; }
        public Episode? Episode { get; set; }
    }

    private sealed class Episode(long sequence)
    {
        public long Sequence { get; } = sequence;
        public bool Pending { get; set; }
        public bool Audited { get; set; }
    }
}
