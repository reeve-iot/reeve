using Reeve.Contracts;
using Reeve.Domain.Alerts;

namespace Reeve.Api.Controllers;

internal static class SystemStatusHostedAlerts
{
    public static int CountOf(string boxId, IReadOnlyDictionary<string, int> attentionByKind) =>
        attentionByKind.Where(pair => AlertKindCatalog.All.TryGetValue(pair.Key, out var kind) && string.Equals(kind.BoxId, boxId, StringComparison.Ordinal))
            .Sum(pair => pair.Value);

    public static SystemStatusBox Apply(SystemStatusBox box, IReadOnlyDictionary<string, int> attentionByKind)
    {
        var count = CountOf(box.Id, attentionByKind);
        if (count == 0 || box.State == "Unavailable") return box;
        var phrase = SystemStatusDecisions.AttentionPhrase(count);
        return box.Fact.Contains(phrase, StringComparison.Ordinal) ? box with { State = "Attention" } : box with { State = "Attention", Fact = $"{box.Fact} · {phrase}" };
    }

    public static SystemStatusBox WhenCountsAreUnavailable(SystemStatusBox box) =>
        StatusBoxCatalog.KindsOf(box.Id).Count == 0 || box.State == "Unavailable" ? box : box with { State = "Unavailable", Fact = $"{box.Fact} · its alerts are unavailable" };
}
