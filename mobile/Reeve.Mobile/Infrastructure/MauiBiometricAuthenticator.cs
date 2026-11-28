using AndroidX.Biometric;
using AndroidX.Fragment.App;
using Plugin.Fingerprint;
using Plugin.Fingerprint.Abstractions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiBiometricAuthenticator : IBiometricAuthenticator
{
    private readonly IFingerprint fingerprint;

    public MauiBiometricAuthenticator()
    {
        fingerprint = CrossFingerprint.Current;
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var availability = await fingerprint.IsAvailableAsync(false);
            return availability;
        }
        catch
        {
            return false;
        }
    }

    public async Task<BiometricAuthenticationOutcome> AuthenticateAsync(string reason, CancellationToken cancellationToken = default)
    {
        if (Microsoft.Maui.ApplicationModel.Platform.CurrentActivity is not FragmentActivity activity)
        {
            return BiometricAuthenticationOutcome.Interrupted;
        }

        var callback = new BiometricPromptCallback();
        try
        {
            var info = new BiometricPrompt.PromptInfo.Builder()
                .SetTitle("Biometric Authentication")
                .SetDescription(reason)
                .SetNegativeButtonText("Cancel")
                .Build();
            var prompt = new BiometricPrompt(activity, callback);
            await using (cancellationToken.Register(() =>
            {
                prompt.CancelAuthentication();
                callback.Complete(BiometricAuthenticationOutcome.Interrupted);
            }))
            {
                prompt.Authenticate(info);
                return await callback.Outcome;
            }
        }
        catch
        {
            return BiometricAuthenticationOutcome.Interrupted;
        }
    }
}

internal sealed class BiometricPromptCallback : BiometricPrompt.AuthenticationCallback
{
    private readonly TaskCompletionSource<BiometricAuthenticationOutcome> outcome =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<BiometricAuthenticationOutcome> Outcome => outcome.Task;

    public void Complete(BiometricAuthenticationOutcome result) => outcome.TrySetResult(result);

    public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult result) =>
        Complete(BiometricAuthenticationOutcome.Authenticated);

    public override void OnAuthenticationError(int errorCode, Java.Lang.ICharSequence errString) =>
        Complete(BiometricUnlockPolicy.FromPromptError(errorCode));
}
