using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Authentication;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class ReeveAndroidAppDriftTests
{
    [Fact]
    public void The_compiled_release_fingerprint_equals_the_committed_asset_links_statement()
    {
        var (packageName, fingerprint) = ReadCommittedStatement();

        ReeveAndroidApp.ReleaseCertificateSha256.Should().Be(
            fingerprint,
            "the served Digital Asset Links statement and the origin the backend accepts describe the "
            + "SAME signing certificate. If they disagree, Android hands the app a credential the "
            + "server then refuses — with a passing frontend suite, a passing render and nothing in "
            + "any log. Regenerate the constant, do not edit it by hand.");
        ReeveAndroidApp.PackageName.Should().Be(packageName);
    }

    [Fact]
    public void The_release_origin_is_a_well_formed_android_origin()
    {
        WebAuthnOriginPolicy.IsWellFormedAndroidOrigin(ReeveAndroidApp.ReleaseOrigin).Should().BeTrue();
        ReeveAndroidApp.ReleaseOrigin.Should().StartWith(WebAuthnOriginPolicy.AndroidOriginPrefix);
    }

    [Fact]
    public void The_release_origin_is_the_committed_fingerprint_re_encoded_and_nothing_else()
    {
        var (_, fingerprint) = ReadCommittedStatement();
        var digest = Convert.FromHexString(fingerprint.Replace(":", string.Empty, StringComparison.Ordinal));
        var expected = Convert.ToBase64String(digest).Replace('+', '-').Replace('/', '_').TrimEnd('=');

        ReeveAndroidApp.ReleaseOrigin.Should().Be(
            WebAuthnOriginPolicy.AndroidOriginPrefix + expected,
            "the origin the host accepts must be the committed certificate in the OTHER encoding — "
            + "not a well-formed string that happens to pass a shape check");
    }

    private static (string PackageName, string Fingerprint) ReadCommittedStatement()
    {
        var path = Path.Combine(FindRepositoryRoot(), "frontend", "public", ".well-known", "assetlinks.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));

        var target = document.RootElement[0].GetProperty("target");
        var fingerprints = target.GetProperty("sha256_cert_fingerprints");
        fingerprints.GetArrayLength().Should().Be(
            1,
            "the committed statement carries exactly ONE fingerprint — extra signing keys are added at "
            + "deploy time through assetlinks.extraFingerprints, never here");

        return (target.GetProperty("package_name").GetString()!, fingerprints[0].GetString()!);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (directory.GetFiles("Reeve.slnx").Length > 0 || directory.GetDirectories(".git").Length > 0)
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "Could not locate the repository root (no Reeve.slnx and no .git above " + AppContext.BaseDirectory + ").");
    }
}
