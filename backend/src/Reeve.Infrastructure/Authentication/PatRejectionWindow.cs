using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication;

public sealed class PatRejectionWindow(TimeProvider timeProvider)
{
    public static readonly TimeSpan Length = TimeSpan.FromHours(1);

    private readonly Lock gate = new();
    private readonly Dictionary<(Guid TokenId, PatRejectionReason Reason), Open> windows = [];

    public bool Opens(Guid tokenId, PatRejectionReason reason, out int unrecorded)
    {
        var now = timeProvider.GetUtcNow();
        lock (gate)
        {
            if (windows.TryGetValue((tokenId, reason), out var open) && now - open.Since < Length)
            {
                windows[(tokenId, reason)] = open with { Unrecorded = open.Unrecorded + 1 };
                unrecorded = 0;
                return false;
            }

            unrecorded = open.Unrecorded;
            windows[(tokenId, reason)] = new Open(now, 0);
            return true;
        }
    }

    private readonly record struct Open(DateTimeOffset Since, int Unrecorded);
}
