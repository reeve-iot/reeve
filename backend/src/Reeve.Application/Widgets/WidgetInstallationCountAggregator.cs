namespace Reeve.Application.Widgets;

public sealed class WidgetInstallationCountAggregator
{
    private readonly IReadOnlyDictionary<(Guid RepositoryId, string WidgetId), int> counts;

    private WidgetInstallationCountAggregator(IReadOnlyDictionary<(Guid, string), int> counts)
    {
        this.counts = counts;
    }

    public static WidgetInstallationCountAggregator From(IEnumerable<(Guid RepositoryId, string WidgetId)> installationKeys)
    {
        var dict = installationKeys
            .GroupBy(k => k)
            .ToDictionary(g => g.Key, g => g.Count());
        return new WidgetInstallationCountAggregator(dict);
    }

    public int GetCount(Guid repositoryId, string widgetId)
    {
        return counts.TryGetValue((repositoryId, widgetId), out var count) ? count : 0;
    }
}
