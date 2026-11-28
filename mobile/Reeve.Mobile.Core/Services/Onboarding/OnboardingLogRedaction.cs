namespace Reeve.Mobile.Core.Services.Onboarding;

public static class OnboardingLogRedaction
{
    public static string Redact(string? setupCodeOrPasscode)
    {
        var length = setupCodeOrPasscode?.Length ?? 0;
        return $"[code length: {length}]";
    }
}
