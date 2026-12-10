using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public partial class MediaPlaneIngestCredentialTests
{
    private static readonly MediaPlaneIngestCredential Credential = new("a-secret-no-installation-shares");
    private static readonly MediaPlaneIngestCredential Elsewhere = new("another-installation-entirely");

    [Fact]
    public void One_path_and_one_secret_give_one_password_wherever_it_is_derived()
    {
        Credential.PasswordFor("reeve-cam-1").Should().Be(Credential.PasswordFor("reeve-cam-1"));
    }

    [Fact]
    public void Two_cameras_do_not_share_a_password()
    {
        Credential.PasswordFor("reeve-cam-1").Should().NotBe(Credential.PasswordFor("reeve-cam-2"));
    }

    [Fact]
    public void Two_installations_do_not_share_a_password()
    {
        Credential.PasswordFor("reeve-cam-1").Should().NotBe(Elsewhere.PasswordFor("reeve-cam-1"));
    }

    [Fact]
    public void One_cameras_password_does_not_open_another()
    {
        Credential.Matches("reeve-cam-2", "reeve-cam-2", Credential.PasswordFor("reeve-cam-1"))
            .Should().BeFalse();
    }

    [Fact]
    public void A_camera_is_opened_by_its_own_password()
    {
        Credential.Matches("reeve-cam-1", "reeve-cam-1", Credential.PasswordFor("reeve-cam-1"))
            .Should().BeTrue();
    }

    [Fact]
    public void A_user_naming_another_camera_is_refused()
    {
        Credential.Matches("reeve-cam-1", "reeve-cam-2", Credential.PasswordFor("reeve-cam-1"))
            .Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void A_missing_password_is_refused_rather_than_compared(string? password)
    {
        Credential.Matches("reeve-cam-1", "reeve-cam-1", password).Should().BeFalse();
    }

    [Fact]
    public void The_password_needs_no_escaping_to_sit_in_a_url()
    {
        var password = Credential.PasswordFor("reeve-cam-1");

        UrlSafeToken().IsMatch(password).Should().BeTrue("it was {0}", password);
        Uri.EscapeDataString(password).Should().Be(password);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex UrlSafeToken();
}
