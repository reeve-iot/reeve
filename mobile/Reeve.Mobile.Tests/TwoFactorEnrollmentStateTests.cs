using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class TwoFactorEnrollmentStateTests
{
    private static readonly string[] Codes =
        ["AAAAA-BBBBB", "CCCCC-DDDDD", "EEEEE-FFFFF"];

    private const string Secret = "JBSWY3DPEHPK3PXP";
    private const string OtpAuthUri = "otpauth://totp/Reeve:alex%40example.com?secret=JBSWY3DPEHPK3PXP&issuer=Reeve";

    [Fact]
    public void A_fresh_carrier_holds_nothing()
    {
        var state = new TwoFactorEnrollmentState();

        using var _ = new AssertionScope();
        state.IsPending.Should().BeFalse();
        state.Secret.Should().BeNull();
        state.OtpAuthUri.Should().BeNull();
        state.BackupCodes.Should().BeEmpty(
            "the codes bind to a collection view before an enrollment exists; the empty case must be an empty list, "
            + "not a null");
        state.BackupCodesAcknowledged.Should().BeFalse();
    }

    [Fact]
    public void Begin_parks_the_secret_the_uri_and_the_codes_unacknowledged()
    {
        var state = new TwoFactorEnrollmentState();

        state.Begin(Secret, OtpAuthUri, Codes);

        using var _ = new AssertionScope();
        state.IsPending.Should().BeTrue();
        state.Secret.Should().Be(Secret);
        state.OtpAuthUri.Should().Be(OtpAuthUri);
        state.BackupCodes.Should().Equal(Codes);
        state.BackupCodesAcknowledged.Should().BeFalse(
            "a freshly-issued set has not been saved by anyone yet; the acknowledgement is the user's, never the "
            + "code's");
    }

    [Fact]
    public void Beginning_again_replaces_the_previous_set_and_resets_the_acknowledgement()
    {
        var state = new TwoFactorEnrollmentState();
        state.Begin(Secret, OtpAuthUri, Codes);
        state.AcknowledgeBackupCodes();

        state.Begin("NEWSECRET2345678", "otpauth://totp/Reeve:alex?secret=NEWSECRET2345678", ["ZZZZZ-YYYYY"]);

        using var _ = new AssertionScope();
        state.IsPending.Should().BeTrue();
        state.Secret.Should().Be("NEWSECRET2345678");
        state.OtpAuthUri.Should().Be(
            "otpauth://totp/Reeve:alex?secret=NEWSECRET2345678",
            "the URI carries the secret; leaving the previous one standing would hand the authenticator a secret "
            + "the server has already replaced, and the confirm would then fail for no visible reason");
        state.BackupCodes.Should().Equal(new[] { "ZZZZZ-YYYYY" });
        state.BackupCodesAcknowledged.Should().BeFalse(
            "the server replaced the unconfirmed enrollment, so the OLD acknowledgement describes codes that no "
            + "longer work — carrying it over would let the confirm gate open over a set nobody has read");
    }

    [Fact]
    public void Acknowledging_is_recorded_and_survives_for_the_next_reader()
    {
        var state = new TwoFactorEnrollmentState();
        state.Begin(Secret, OtpAuthUri, Codes);

        state.AcknowledgeBackupCodes();

        using var _ = new AssertionScope();
        state.BackupCodesAcknowledged.Should().BeTrue();
        state.IsPending.Should().BeTrue("acknowledging is not confirming; the enrollment is still in flight");
        state.Secret.Should().Be(Secret);
        state.OtpAuthUri.Should().Be(OtpAuthUri);
        state.BackupCodes.Should().Equal(Codes, "acknowledging is not dismissing — the codes stay readable");
    }

    [Fact]
    public void Acknowledging_with_nothing_in_flight_is_a_safe_no_op_before_and_after_an_enrollment()
    {
        var virgin = new TwoFactorEnrollmentState();

        var act = () => virgin.AcknowledgeBackupCodes();

        act.Should().NotThrow(
            "the view-model writes the acknowledgement through on every change of its bound switch, including "
            + "while restoring a screen that has no enrollment in flight");

        var confirmed = new TwoFactorEnrollmentState();
        confirmed.Begin(Secret, OtpAuthUri, Codes);
        confirmed.AcknowledgeBackupCodes();
        confirmed.Clear();

        confirmed.AcknowledgeBackupCodes();

        using var _ = new AssertionScope();
        virgin.BackupCodesAcknowledged.Should().BeFalse(
            "there is nothing to have saved, so the carrier must not claim anything was");
        confirmed.BackupCodesAcknowledged.Should().BeFalse(
            "the enrollment was confirmed and swept; an acknowledgement landing afterwards would mark a set that "
            + "no longer exists as saved");
        virgin.IsPending.Should().BeFalse("acknowledging must not bring an enrollment into being");
        confirmed.IsPending.Should().BeFalse();
        virgin.BackupCodes.Should().BeEmpty();
        confirmed.BackupCodes.Should().BeEmpty();
    }

    [Fact]
    public void Clear_erases_every_field_and_not_merely_the_one_a_reader_would_check()
    {
        var state = new TwoFactorEnrollmentState();
        state.Begin(Secret, OtpAuthUri, Codes);
        state.AcknowledgeBackupCodes();

        state.Clear();

        using var _ = new AssertionScope();
        state.IsPending.Should().BeFalse();
        state.Secret.Should().BeNull();
        state.OtpAuthUri.Should().BeNull();
        state.BackupCodes.Should().BeEmpty(
            "the codes are shown exactly once; a Clear that kept them leaves them readable on a singleton for the "
            + "rest of the process");
        state.BackupCodesAcknowledged.Should().BeFalse();
    }

    [Fact]
    public void The_parked_codes_cannot_be_mutated_through_the_list_the_caller_handed_in()
    {
        var mutable = new List<string> { "AAAAA-BBBBB" };
        var state = new TwoFactorEnrollmentState();
        state.Begin(Secret, OtpAuthUri, mutable);

        mutable.Add("SNEAKY-CODE");

        state.BackupCodes.Should().Equal(
            new[] { "AAAAA-BBBBB" },
            "the carrier takes its own copy; sharing the caller's list would let a later mutation change what the "
            + "user was told to write down");
    }

    [Fact]
    public void The_whole_lifecycle_is_reachable_through_the_seam_the_view_model_depends_on()
    {
        ITwoFactorEnrollmentState state = new TwoFactorEnrollmentState();

        state.Begin(Secret, OtpAuthUri, Codes);
        state.AcknowledgeBackupCodes();

        using (new AssertionScope())
        {
            state.IsPending.Should().BeTrue();
            state.Secret.Should().Be(Secret);
            state.OtpAuthUri.Should().Be(OtpAuthUri);
            state.BackupCodes.Should().Equal(Codes);
            state.BackupCodesAcknowledged.Should().BeTrue();
        }

        state.Clear();

        using var _ = new AssertionScope();
        state.IsPending.Should().BeFalse();
        state.Secret.Should().BeNull();
        state.OtpAuthUri.Should().BeNull();
        state.BackupCodes.Should().BeEmpty();
        state.BackupCodesAcknowledged.Should().BeFalse();
    }
}
