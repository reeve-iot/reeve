using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class BiometricUnlockPolicyTests
{
    [Theory]
    [InlineData(7)]
    [InlineData(9)]
    public void Too_many_wrong_fingerprints_is_a_denial(int lockout)
    {
        BiometricUnlockPolicy.FromPromptError(lockout).Should().Be(BiometricAuthenticationOutcome.Denied);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(13)]
    public void The_user_closing_the_prompt_is_a_dismissal(int cancelled)
    {
        BiometricUnlockPolicy.FromPromptError(cancelled).Should().Be(BiometricAuthenticationOutcome.Dismissed);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    public void A_phone_without_a_sensor_or_an_enrolled_finger_is_unavailable(int missing)
    {
        BiometricUnlockPolicy.FromPromptError(missing).Should().Be(BiometricAuthenticationOutcome.Unavailable);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(15)]
    [InlineData(99)]
    public void A_prompt_the_system_ended_or_could_not_run_is_an_interruption(int errorCode)
    {
        BiometricUnlockPolicy.FromPromptError(errorCode).Should().Be(BiometricAuthenticationOutcome.Interrupted);
    }

    [Theory]
    [InlineData(BiometricAuthenticationOutcome.Authenticated, BiometricUnlockStep.Enter)]
    [InlineData(BiometricAuthenticationOutcome.Unavailable, BiometricUnlockStep.Enter)]
    [InlineData(BiometricAuthenticationOutcome.Denied, BiometricUnlockStep.SignOut)]
    [InlineData(BiometricAuthenticationOutcome.Dismissed, BiometricUnlockStep.Background)]
    [InlineData(BiometricAuthenticationOutcome.Interrupted, BiometricUnlockStep.OfferRetry)]
    public void Each_outcome_leads_to_one_step(BiometricAuthenticationOutcome outcome, BiometricUnlockStep step)
    {
        BiometricUnlockPolicy.StepFor(outcome).Should().Be(step);
    }
}
