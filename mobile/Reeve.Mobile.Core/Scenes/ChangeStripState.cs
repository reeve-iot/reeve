using Reeve.Contracts;

namespace Reeve.Mobile.Core.Scenes;

public sealed record ChangeStripState(string Message, bool Visible);

public static class ChangeStrip
{
    public const string SceneLabel = "Leaving";

    public const string FailureMessage = "Couldn't run that. Please try again.";

    public static ChangeStripState Failure() => new(FailureMessage, Visible: true);

    public static ChangeStripState FromSceneActivation(SceneActivationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new ChangeStripState($"{SceneLabel} · {ChangedPhrase(result.DispatchedActionCount)}", Visible: true);
    }

    public static ChangeStripState FromMultiDeviceAction(int changedCount, string? label = null)
    {
        var phrase = ChangedPhrase(changedCount);
        var message = string.IsNullOrWhiteSpace(label) ? phrase : $"{label} · {phrase}";
        return new ChangeStripState(message, Visible: true);
    }

    private static string ChangedPhrase(int count) =>
        $"{count} {(count == 1 ? "thing" : "things")} changed";
}
