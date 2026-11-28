using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Plugins;

public sealed class RejectedOciTagMemo
{
    private const int MaxEntries = 4096;

    private readonly ConcurrentDictionary<(string Repository, string Tag), string> rejected = new();

    private readonly ConcurrentDictionary<(string Repository, string Tag), string> walked = new();

    public bool TryGetDigest(string repository, string tag, out string digest)
    {
        var found = rejected.TryGetValue((repository, tag), out var known);
        digest = known ?? string.Empty;
        return found;
    }

    public void Reject(string repository, string tag, string digest)
    {
        if (rejected.Count >= MaxEntries)
            rejected.Clear();
        rejected[(repository, tag)] = digest;
    }

    public void Forget(string repository, string tag) => rejected.TryRemove((repository, tag), out _);

    public bool TryGetWalkedDigest(string repository, string tag, out string digest)
    {
        var found = walked.TryGetValue((repository, tag), out var known);
        digest = known ?? string.Empty;
        return found;
    }

    public void RememberWalked(string repository, string tag, string digest)
    {
        if (walked.Count >= MaxEntries)
            walked.Clear();
        walked[(repository, tag)] = digest;
    }

    public void ForgetWalked(string repository, string tag) => walked.TryRemove((repository, tag), out _);
}
