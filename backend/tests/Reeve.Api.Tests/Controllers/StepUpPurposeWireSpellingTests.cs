using System.Reflection;
using AwesomeAssertions;
using Reeve.Api.Controllers;
using Reeve.Application.Authentication;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class StepUpPurposeWireSpellingTests
{
    private static IReadOnlyDictionary<string, StepUpPurpose> WirePurposes() =>
        (IReadOnlyDictionary<string, StepUpPurpose>)typeof(StepUpController)
            .GetField("WirePurposes", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    [Fact]
    public void Every_purpose_has_a_wire_spelling()
    {
        WirePurposes().Values.Should().BeEquivalentTo(Enum.GetValues<StepUpPurpose>());
    }

    [Theory]
    [InlineData("disable_2fa", StepUpPurpose.DisableTwoFactor)]
    [InlineData("revoke_credential", StepUpPurpose.RevokeCredential)]
    [InlineData("regenerate_backup_codes", StepUpPurpose.RegenerateBackupCodes)]
    [InlineData("add_factor", StepUpPurpose.AddFactor)]
    [InlineData("create_password", StepUpPurpose.CreatePassword)]
    public void The_spellings_are_pinned(string wire, StepUpPurpose expected)
    {
        WirePurposes()[wire].Should().Be(expected);
    }
}
