using System.Collections.Concurrent;
using Reeve.Application.Abstractions;
using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Secrets;

public sealed class CachedSecretResolver(
    ISecretResolver inner,
    IKnownSecretRegistry knownSecretRegistry,
    ISecretResolutionFailureAuditor failureAuditor) : ISecretResolver
{
    private readonly ConcurrentDictionary<string, SecretValue> cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);
    public bool TryGetCachedValue(string reference, out SecretValue value)
    {
        if (cache.TryGetValue(reference, out var cached))
        {
            value = cached;
            return true;
        }
        value = null!;
        return false;
    }

    public void RetainReferences(IReadOnlySet<string> references)
    {
        foreach (var reference in cache.Keys)
            if (!references.Contains(reference)) cache.TryRemove(reference, out _);
    }

    public async Task<SecretRefreshResult> RefreshAsync(CancellationToken cancellationToken = default)
        => await RefreshAsync(cache.Keys.ToArray(), cancellationToken).ConfigureAwait(false);

    public Task<SecretRefreshResult> RefreshAsync(IEnumerable<string> references, CancellationToken cancellationToken = default)
        => RefreshAsync(references, beforeFetch: null, cancellationToken);

    public async Task<SecretRefreshResult> RefreshAsync(IEnumerable<string> references, Action? beforeFetch, CancellationToken cancellationToken = default)
    {
        var changed = new List<string>();
        var unverified = new List<string>();
        var failed = new List<(string Reference, SecretProviderFailureKind Kind)>();
        foreach (var reference in references.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var gate = gates.GetOrAdd(reference, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            var attempt = 0L;
            SecretResolutionFailureAudit? audit = null;
            try
            {
                beforeFetch?.Invoke();
                attempt = failureAuditor.BeginProviderAttempt(reference);
                var hadPrior = cache.TryGetValue(reference, out var prior);
                var next = await inner.ResolveAsync(reference, cancellationToken).ConfigureAwait(false);
                failureAuditor.RecordProviderSuccess(reference, attempt);
                knownSecretRegistry.Register(ReferenceSourceKey(reference), next.Value);
                cache[reference] = next;
                if (!hadPrior) unverified.Add(reference);
                else if (!string.Equals(prior!.Value, next.Value, StringComparison.Ordinal))
                    changed.Add(reference);
            }
            catch (SecretProviderException ex)
            {
                failed.Add((reference, ex.Kind));
                audit = failureAuditor.RecordProviderFailure(reference, ex.Kind, attempt);
            }
            finally
            {
                gate.Release();
            }
            if (audit is not null)
                await failureAuditor.WriteProviderFailureAuditAsync(audit, cancellationToken).ConfigureAwait(false);
        }
        return new SecretRefreshResult(changed, unverified, failed);
    }

    public async Task<SecretValue> ResolveAsync(string reference, CancellationToken cancellationToken = default)
        => (await ResolveCoreAsync(reference, auditProviderCall: false, cancellationToken).ConfigureAwait(false)).Value;

    public Task<SecretResolutionResult> ResolveForWorkloadAsync(string reference, CancellationToken cancellationToken = default) =>
        ResolveCoreAsync(reference, auditProviderCall: true, cancellationToken);

    public Task<SecretResolutionResult> ResolveAuditedAsync(string reference, CancellationToken cancellationToken = default) =>
        ResolveCoreAsync(reference, auditProviderCall: true, cancellationToken);

    private async Task<SecretResolutionResult> ResolveCoreAsync(string reference, bool auditProviderCall, CancellationToken cancellationToken)
    {
        var gate = gates.GetOrAdd(reference, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var attempt = 0L;
        SecretValue? resolved = null;
        SecretProviderException? failure = null;
        SecretResolutionFailureAudit? audit = null;
        try
        {
            if (cache.TryGetValue(reference, out var cached))
                return new SecretResolutionResult(cached, false);
            if (auditProviderCall) attempt = failureAuditor.BeginProviderAttempt(reference);
            try
            {
                resolved = await inner.ResolveAsync(reference, cancellationToken).ConfigureAwait(false);
                if (auditProviderCall) failureAuditor.RecordProviderSuccess(reference, attempt);
                knownSecretRegistry.Register(ReferenceSourceKey(reference), resolved.Value);
                cache[reference] = resolved;
            }
            catch (SecretProviderException exception)
            {
                if (auditProviderCall) audit = failureAuditor.RecordProviderFailure(reference, exception.Kind, attempt);
                failure = exception;
            }
        }
        finally
        {
            gate.Release();
        }
        if (audit is not null)
            await failureAuditor.WriteProviderFailureAuditAsync(audit, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return new SecretResolutionResult(resolved!, true);
    }

    public async Task<SecretValue> ResolveUncachedAsync(string reference, CancellationToken cancellationToken = default)
    {
        var attempt = failureAuditor.BeginProviderAttempt(reference);
        try
        {
            var value = await inner.ResolveAsync(reference, cancellationToken).ConfigureAwait(false);
            failureAuditor.RecordProviderSuccess(reference, attempt);
            return value;
        }
        catch (SecretProviderException exception)
        {
            var audit = failureAuditor.RecordProviderFailure(reference, exception.Kind, attempt);
            if (audit is not null)
                await failureAuditor.WriteProviderFailureAuditAsync(audit, cancellationToken).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            var audit = failureAuditor.RecordProviderFailure(reference, SecretProviderFailureKind.InvalidReference, attempt);
            if (audit is not null)
                await failureAuditor.WriteProviderFailureAuditAsync(audit, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private static string ReferenceSourceKey(string reference) =>
        "secret-reference:" + (SecretReferenceParser.IsReference(reference) ? reference : "ref:" + reference);
}

public sealed record SecretRefreshResult(
    IReadOnlyList<string> ChangedReferences,
    IReadOnlyList<string> UnverifiedReferences,
    IReadOnlyList<(string Reference, SecretProviderFailureKind Kind)> FailedReferences);

public sealed record SecretResolutionResult(SecretValue Value, bool ProviderCalled);
