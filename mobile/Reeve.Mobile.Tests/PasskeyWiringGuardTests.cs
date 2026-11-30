using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Tests;

public sealed class PasskeyWiringGuardTests
{
    private static readonly Dictionary<string, PasskeyOutcome> ErrorTable = new(StringComparer.Ordinal)
    {
        ["androidx.credentials.exceptions.NoCredentialException"] = PasskeyOutcome.Unavailable,
        ["androidx.credentials.exceptions.GetCredentialCancellationException"] = PasskeyOutcome.Cancelled,

        ["androidx.credentials.exceptions.domerrors.InvalidStateError"] = PasskeyOutcome.AlreadyRegistered,
    };

    [Fact]
    public void A_phone_already_registered_is_reported_as_already_registered_not_as_a_failure()
    {
        var result = PasskeyAttempt.Describe(
            ErrorTable, "androidx.credentials.exceptions.domerrors.InvalidStateError", null);

        result.Outcome.Should().Be(
            PasskeyOutcome.AlreadyRegistered,
            "the platform did exactly what the server asked it to do. Reporting that as a failure is the app calling "
            + "its own correct behaviour a bug, in front of the user");
        result.ResponseJson.Should().BeNull("a refusal produced no platform response");
        result.Diagnostic.Should().Be(
            "androidx.credentials.exceptions.domerrors.InvalidStateError",
            "the DOM error's own name is what a bug report needs to tell this refusal from any other DOM failure");
    }

    [Fact]
    public void An_unreadable_dom_error_still_falls_back_to_the_generic_failure()
    {
        var result = PasskeyAttempt.Describe(
            ErrorTable,
            "androidx.credentials.exceptions.publickeycredential.CreatePublicKeyCredentialDomException",
            null);

        result.Outcome.Should().Be(
            PasskeyOutcome.Failed,
            "an unreadable DOM error is an unclassified error, and guessing AlreadyRegistered from the exception "
            + "class alone would tell users their phone is already registered every time any DOM error at all "
            + "occurred — including the ones that really are faults");
        result.Diagnostic.Should().Be(
            "androidx.credentials.exceptions.publickeycredential.CreatePublicKeyCredentialDomException",
            "the raw name has to survive to the log precisely when nothing classified it");
    }

    [Fact]
    public void A_mapped_error_class_becomes_its_outcome_and_carries_the_class_name_as_the_diagnostic()
    {
        var unavailable = PasskeyAttempt.Describe(
            ErrorTable, "androidx.credentials.exceptions.NoCredentialException", null);

        unavailable.Outcome.Should().Be(
            PasskeyOutcome.Unavailable,
            "the table is the whole point: a phone with no credential provider must reach the coordinator as "
            + "Unavailable so it offers TOTP, not as a failure that dead-ends");
        unavailable.ResponseJson.Should().BeNull("an error produced no platform response");
        unavailable.Diagnostic.Should().Be(
            "androidx.credentials.exceptions.NoCredentialException",
            "the Java class name is the one machine string that tells a bug report WHICH platform signal arrived");

        PasskeyAttempt.Describe(ErrorTable, "androidx.credentials.exceptions.GetCredentialCancellationException", null)
            .Outcome.Should().Be(PasskeyOutcome.Cancelled, "the user closed the sheet");
    }

    [Fact]
    public void An_unmapped_error_class_is_Failed_and_never_silently_Unavailable()
    {
        var result = PasskeyAttempt.Describe(ErrorTable, "androidx.credentials.exceptions.GetCredentialUnknownException", null);

        result.Outcome.Should().Be(
            PasskeyOutcome.Failed,
            "an error nobody classified is a failure. Defaulting to Unavailable would tell a user their phone cannot "
            + "do passkeys every time anything at all went wrong, and would hide the defect behind a plausible "
            + "fallback the coordinators already handle gracefully");
        result.Diagnostic.Should().Be(
            "androidx.credentials.exceptions.GetCredentialUnknownException",
            "an unclassified error is exactly the case where the raw name has to survive to the log");
    }

    [Fact]
    public void An_error_wins_over_whatever_the_response_reader_produced()
    {
        var result = PasskeyAttempt.Describe(
            ErrorTable, "androidx.credentials.exceptions.NoCredentialException", """{"id":"AAAA"}""");

        result.Outcome.Should().Be(
            PasskeyOutcome.Unavailable,
            "OnError and OnResult are separate callbacks and only one of them fires, but the head reads the response "
            + "unconditionally on the way in. An implementation that preferred the response would report a SUCCESS "
            + "from a failed attempt and hand the backend a body the platform never signed");
        result.ResponseJson.Should().BeNull("nothing may travel to the verify endpoint from an errored attempt");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_success_callback_with_no_response_json_is_a_failure_not_a_success(string? responseJson)
    {
        var result = PasskeyAttempt.Describe(ErrorTable, null, responseJson);

        result.Outcome.Should().Be(
            PasskeyOutcome.Failed,
            "the platform answered with a credential shape the reader did not recognise. Reporting Success with a "
            + "null body would send an empty assertion to the backend and surface as an opaque 400 the user cannot "
            + "act on");
        result.Diagnostic.Should().Be(PasskeyAttempt.UnexpectedResponse);
        result.ResponseJson.Should().BeNull();
    }

    [Fact]
    public void A_real_response_crosses_back_verbatim()
    {
        const string ResponseJson = """{"id":"AAAA","response":{"signature":"BBBB"}}""";

        var result = PasskeyAttempt.Describe(ErrorTable, null, ResponseJson);

        result.Outcome.Should().Be(PasskeyOutcome.Success);
        result.ResponseJson.Should().Be(
            ResponseJson,
            "the platform's response JSON reaches the backend byte-for-byte — nothing in this app reshapes WebAuthn "
            + "JSON, in either direction");
        result.Diagnostic.Should().BeNull("a success has nothing to diagnose");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void An_unavailable_with_no_diagnostic_still_names_something(string? diagnostic)
    {
        var result = PasskeyAttempt.Unavailable(diagnostic);

        result.Outcome.Should().Be(PasskeyOutcome.Unavailable);
        result.Diagnostic.Should().Be(
            PasskeyAttempt.UnknownError,
            "the coordinators substitute their own code for a null diagnostic, which is correct but loses WHERE the "
            + "attempt stopped; a blank one here would be indistinguishable from a platform that never ran");
    }

    [Fact]
    public void The_diagnostics_are_machine_codes_and_not_user_facing_copy()
    {
        foreach (var diagnostic in new[]
                 {
                     PasskeyAttempt.NoForegroundActivity,
                     PasskeyAttempt.NoCredentialManager,
                     PasskeyAttempt.UnexpectedResponse,
                     PasskeyAttempt.UnknownError,
                 })
        {
            diagnostic.Should().MatchRegex(
                "^[a-z0-9_]+$",
                "PasskeyResult.Diagnostic is documented as a short machine string for logs and tests, never copy. "
                + "The moment one reads like a sentence somebody will render it, and this app's user-facing passkey "
                + "copy lives in the two coordinators where it is pinned");
        }

        new[]
        {
            PasskeyAttempt.NoForegroundActivity,
            PasskeyAttempt.NoCredentialManager,
            PasskeyAttempt.UnexpectedResponse,
            PasskeyAttempt.UnknownError,
        }.Should().OnlyHaveUniqueItems("two stops that report the same code cannot be told apart in a bug report");
    }
}
