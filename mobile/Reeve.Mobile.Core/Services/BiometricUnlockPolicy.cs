using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public enum BiometricUnlockStep
{
    Enter,

    SignOut,

    Background,

    OfferRetry,
}

public static class BiometricUnlockPolicy
{
    private const int ErrorLockout = 7;
    private const int ErrorLockoutPermanent = 9;
    private const int ErrorNoBiometrics = 11;
    private const int ErrorHardwareNotPresent = 12;
    private const int ErrorUserCanceled = 10;
    private const int ErrorNegativeButton = 13;

    public static BiometricAuthenticationOutcome FromPromptError(int errorCode) => errorCode switch
    {
        ErrorLockout or ErrorLockoutPermanent => BiometricAuthenticationOutcome.Denied,
        ErrorUserCanceled or ErrorNegativeButton => BiometricAuthenticationOutcome.Dismissed,
        ErrorNoBiometrics or ErrorHardwareNotPresent => BiometricAuthenticationOutcome.Unavailable,
        _ => BiometricAuthenticationOutcome.Interrupted,
    };

    public static BiometricUnlockStep StepFor(BiometricAuthenticationOutcome outcome) => outcome switch
    {
        BiometricAuthenticationOutcome.Authenticated or BiometricAuthenticationOutcome.Unavailable
            => BiometricUnlockStep.Enter,
        BiometricAuthenticationOutcome.Denied => BiometricUnlockStep.SignOut,
        BiometricAuthenticationOutcome.Dismissed => BiometricUnlockStep.Background,
        _ => BiometricUnlockStep.OfferRetry,
    };
}
