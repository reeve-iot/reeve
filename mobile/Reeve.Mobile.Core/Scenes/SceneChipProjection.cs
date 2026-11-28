using Reeve.Contracts;

namespace Reeve.Mobile.Core.Scenes;

public sealed record SceneChip(Guid Id, string Name, bool IsRunning);

public sealed record SceneChipSplit(IReadOnlyList<SceneChip> Visible, IReadOnlyList<SceneChip> Hidden)
{
    public bool HasMore => Hidden.Count > 0;

    public string MoreLabel => HasMore ? $"+{Hidden.Count}" : string.Empty;
}

public static class SceneChipProjection
{
    public static IReadOnlyList<SceneChip> Project(
        IReadOnlyCollection<SceneSummaryResponse> scenes,
        Guid? runningSceneId = null)
    {
        ArgumentNullException.ThrowIfNull(scenes);

        return scenes
            .Where(s => s.IsEnabled)
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => new SceneChip(s.Id, s.Name, s.Id == runningSceneId))
            .ToList();
    }

    public static SceneChipSplit Split(IReadOnlyList<SceneChip> chips, int maxVisible = MaxVisible)
    {
        ArgumentNullException.ThrowIfNull(chips);
        return chips.Count <= maxVisible
            ? new SceneChipSplit(chips, [])
            : new SceneChipSplit(chips.Take(maxVisible).ToList(), chips.Skip(maxVisible).ToList());
    }

    public const int MaxVisible = 6;
}
