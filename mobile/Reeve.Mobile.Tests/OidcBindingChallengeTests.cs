using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class OidcBindingChallengeTests
{
    private const string GoldenVerifier = "reeve-native-oidc-golden-verifier";
    private const string GoldenChallenge = "qSLRL5Zg0WSzIajIOcXkYc1X2XBu2r5ZeyX8GgyMB3o";

    [Fact]
    public void Compute_matches_the_golden_vector_the_backend_pins()
    {
        OidcBindingChallenge.Compute(GoldenVerifier).Should().Be(GoldenChallenge,
            "the backend's OidcNativeFlowApiTests pins this exact pair; a different base64url " +
            "transform here fails every native sign-in with an indistinguishable 401");
    }

    [Fact]
    public void A_commitment_is_forty_three_characters_of_url_safe_base64()
    {
        OidcBindingChallenge.Compute(new ChallengeBinding().Mint())
            .Should().MatchRegex("^[A-Za-z0-9_-]{43}$",
                "the backend rejects anything else at /api/auth/oidc/start before the flow begins");
    }

    [Fact]
    public void This_type_does_not_mint_and_could_not_replace_the_binding()
    {
        typeof(OidcBindingChallenge).GetMethods(
                System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.Static
                | System.Reflection.BindingFlags.DeclaredOnly)
            .Select(method => method.Name)
            .Should().BeEquivalentTo(["Compute"],
                "Compute is the whole surface — a mint here would be a second source of the one " +
                "value the whole binding depends on being single");
    }

    [Fact]
    public void The_callback_uri_is_the_uri_the_backend_redirects_to()
    {
        NativeOidcCallback.Url.Should().Be(NativeOidcDefaults.CallbackUri,
            "the app hands this URI to the platform authenticator and the backend redirects to " +
            "NativeOidcDefaults.CallbackUri; if they differ the authenticator never completes and " +
            "the sign-in hangs until the user backs out of the browser");
    }

    [Fact]
    public void The_callback_uri_is_the_apps_own_scheme_and_carries_no_deployment_address()
    {
        NativeOidcCallback.Url.Should().Be($"{NativeOidcCallback.Scheme}://{NativeOidcCallback.Host}");

        NativeOidcCallback.Url.Should().NotStartWith("http",
            "an https callback would be an App Link, whose android:host is fixed in the manifest at " +
            "build time and therefore cannot verify against an arbitrary operator's domain");

        NativeOidcCallback.Url.Should().NotContainAny(
            new[] { "reeve.local", "example.com", "REPLACE" },
            "nothing deployment-specific may appear here; a per-operator host constant would " +
            "require a per-operator APK rebuild");

        NativeOidcCallback.Host.Should().NotContain("/",
            "WebOidcAuthenticator rebuilds its result as {scheme}://{host}?{query} and drops "
            + "everything else, so a path here would be a value that exists in this constant and "
            + "nowhere else — the sign-in would hang with nothing to point at");
    }
}
