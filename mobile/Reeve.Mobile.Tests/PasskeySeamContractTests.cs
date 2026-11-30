using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Tests;

public sealed class PasskeySeamContractTests
{
    [Fact]
    public void The_outcome_enum_is_exactly_the_five_cases_the_app_behaves_differently_about()
    {
        Enum.GetNames<PasskeyOutcome>().Should().BeEquivalentTo(
            new[] { "Success", "Cancelled", "Unavailable", "Failed", "AlreadyRegistered" },
            "the reduction IS the contract. Android's Credential Manager raises a dozen exception types and the "
            + "coordinators branch on exactly these: show the response, say nothing, offer the OTHER second factors, "
            + "report a failure, or say the phone is already on the account. Adding a case silently gives every "
            + "existing `switch` a fall-through arm no test covers; folding Unavailable back into Failed is the one "
            + "that costs a user their login, because a phone with no credential provider is a NORMAL phone and must "
            + "be offered TOTP instead of a dead end. AlreadyRegistered was the fifth and it was earned by a user "
            + "report: WebAuthnService.cs:118-129 puts every active credential in ExcludeCredentials, so an "
            + "authenticator asked to register a phone twice refuses CORRECTLY, and with only four cases that "
            + "correct refusal arrived as Failed — 'The passkey could not be created.' A right answer delivered as "
            + "a fault");
    }

    [Fact]
    public void The_seam_carries_webauthn_json_across_verbatim_in_both_directions()
    {
        foreach (var name in new[] { nameof(IPasskeyAuthenticator.GetAssertionAsync), nameof(IPasskeyAuthenticator.CreateCredentialAsync) })
        {
            var method = typeof(IPasskeyAuthenticator).GetMethod(name);

            method.Should().NotBeNull("{0} is the seam member this fact is about", name);

            method!.ReturnType.Should().Be(
                typeof(Task<PasskeyResult>),
                "{0} must answer with the outcome record, not with a bare string or bool — the Cancelled/Unavailable "
                + "split has nowhere to live otherwise", name);

            var parameters = method.GetParameters();

            parameters.Should().HaveCount(2, "{0} takes the options JSON and a cancellation token, nothing else", name);
            parameters[0].ParameterType.Should().Be(
                typeof(string),
                "the backend's options JSON crosses {0} verbatim; a typed parameter would mean the app reshapes "
                + "WebAuthn JSON, which nothing in this app is allowed to do", name);
            parameters[1].ParameterType.Should().Be(
                typeof(CancellationToken), "{0} is cancellable like every other async seam member", name);
        }

        typeof(PasskeyResult).GetProperty(nameof(PasskeyResult.ResponseJson))!.PropertyType.Should().Be(
            typeof(string),
            "the platform's response crosses back verbatim too — same reason, other direction");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public void A_phone_with_no_name_set_falls_back_instead_of_enrolling_a_blank(string? platformName)
    {
        DeviceNameFallback.Apply(platformName).Should().Be(
            DeviceNameFallback.Value,
            "the enrolment endpoint refuses a blank friendly name, so an unset Android system setting would cost the "
            + "user the passkey they just created — a baffling failure with no message that names its cause");
    }

    [Fact]
    public void A_real_device_name_reaches_the_credential_list_as_the_user_wrote_it()
    {
        DeviceNameFallback.Apply("Pixel 8").Should().Be(
            "Pixel 8", "the whole point of the seam is that the user recognises the row");
        DeviceNameFallback.Apply("  Pixel 8  ").Should().Be(
            "Pixel 8",
            "Android's device_name setting is free text and round-trips whatever was typed; leading whitespace makes "
            + "a credential row that sorts and reads wrongly for the life of the credential");
    }
}
