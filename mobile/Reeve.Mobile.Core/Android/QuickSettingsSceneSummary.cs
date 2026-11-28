namespace Reeve.Mobile.Core.Android;

public static class QuickSettingsSceneSummary
{
    public static string Describe(IEnumerable<string> mappedSceneNames, int slotCount)
    {
        var names = mappedSceneNames.ToList();
        return names.Count == 0 ? "None set" : $"{names.Count} of {slotCount} set · {string.Join(", ", names)}";
    }
}
