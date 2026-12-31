using System.Collections.Frozen;

namespace Reeve.Infrastructure.Authorization.Reconciling;

public sealed class SenderNames(Guid readerUserId, bool everyone, IReadOnlyDictionary<Guid, string> names)
{
    public static SenderNames Nobody { get; } = new(Guid.Empty, false, FrozenDictionary<Guid, string>.Empty);

    public string? Of(Guid? senderUserId) =>
        senderUserId is { } sender && (everyone || sender == readerUserId) ? names.GetValueOrDefault(sender) : null;
}
