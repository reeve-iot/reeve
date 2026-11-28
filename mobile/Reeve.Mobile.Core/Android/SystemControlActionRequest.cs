namespace Reeve.Mobile.Core.Android;

public enum SystemControlActionKind
{
    Boolean = 0,

    Float = 1,

    Mode = 2,

    Command = 3,
}

public sealed record SystemControlActionRequest(
    string? TemplateId,
    SystemControlActionKind Kind,
    bool? BoolValue = null,
    float? FloatValue = null,
    int? ModeValue = null,
    string? ChallengeValue = null)
{
    public const string ChallengeConfirmedSentinel = "true";

    public bool IsChallengeConfirmed => ChallengeValue is not null;

    public static SystemControlActionRequest ForBoolean(string? templateId, bool newState, string? challengeValue = null) =>
        new(templateId, SystemControlActionKind.Boolean, BoolValue: newState, ChallengeValue: challengeValue);

    public static SystemControlActionRequest ForFloat(string? templateId, float newValue, string? challengeValue = null) =>
        new(templateId, SystemControlActionKind.Float, FloatValue: newValue, ChallengeValue: challengeValue);

    public static SystemControlActionRequest ForMode(string? templateId, int newMode, string? challengeValue = null) =>
        new(templateId, SystemControlActionKind.Mode, ModeValue: newMode, ChallengeValue: challengeValue);

    public static SystemControlActionRequest ForCommand(string? templateId, string? challengeValue = null) =>
        new(templateId, SystemControlActionKind.Command, ChallengeValue: challengeValue);
}
