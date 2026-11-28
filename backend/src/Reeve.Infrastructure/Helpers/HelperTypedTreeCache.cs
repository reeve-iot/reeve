using System.Collections.Concurrent;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

public sealed record HelperTypingInputs(string Body, string ResultType, string TypingSignature);

public sealed class HelperTypedTreeCache
{
    private readonly ConcurrentDictionary<Guid, (HelperTypingInputs Inputs, TypedExpression Tree)> _entries = new();

    public TypedExpression? TryGet(Guid helperId, HelperTypingInputs inputs)
        => _entries.TryGetValue(helperId, out var entry) && entry.Inputs == inputs ? entry.Tree : null;

    public void Store(Guid helperId, HelperTypingInputs inputs, TypedExpression tree)
        => _entries[helperId] = (inputs, tree);

    internal TypedExpression? HeldFor(Guid helperId) => _entries.TryGetValue(helperId, out var entry) ? entry.Tree : null;

    public void Remove(Guid helperId) => _entries.TryRemove(helperId, out _);
}
