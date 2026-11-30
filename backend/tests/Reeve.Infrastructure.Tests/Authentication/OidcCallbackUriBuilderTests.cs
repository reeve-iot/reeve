using AwesomeAssertions;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcCallbackUriBuilderTests
{
    private const string BaseUrl = "https://reeve.example.com";
    private const string BaseUrlHttp = "http://localhost:5173";

    [Theory]
    [InlineData("/api/auth/oidc/callback", BaseUrl, "https://reeve.example.com/api/auth/oidc/callback")]
    [InlineData("api/auth/oidc/callback", BaseUrl, "https://reeve.example.com/api/auth/oidc/callback")]
    [InlineData("/callback", BaseUrlHttp, "http://localhost:5173/callback")]
    [InlineData("/api/auth/oidc/callback", "https://host.example.com/", "https://host.example.com/api/auth/oidc/callback")]
    [InlineData("/some/path", BaseUrl, "https://reeve.example.com/some/path")]
    [InlineData("/", BaseUrl, "https://reeve.example.com/")]
    public void BuildCallbackUri_relative_path_produces_absolute_https_url(
        string callbackPath, string baseUrl, string expected)
    {
        var result = AuthService.BuildCallbackUri(callbackPath, baseUrl);

        result.Should().Be(expected);
        Uri.TryCreate(result, UriKind.Absolute, out var uri).Should().BeTrue();
        uri!.Scheme.Should().BeOneOf("http", "https",
            "callback URI must use http or https scheme, never file://");
    }

    [Theory]
    [InlineData("https://external.example.com/callback")]
    [InlineData("http://localhost:5000/api/auth/oidc/callback")]
    public void BuildCallbackUri_absolute_https_path_is_returned_unchanged(string callbackPath)
    {
        var result = AuthService.BuildCallbackUri(callbackPath, BaseUrl);

        result.Should().Be(callbackPath);
    }

    [Theory]
    [InlineData("file:///api/auth/oidc/callback")]
    [InlineData("file:///etc/passwd")]
    public void BuildCallbackUri_file_scheme_in_callbackPath_is_rejected_and_falls_back_to_base_url(
        string fileCallbackPath)
    {
        var result = AuthService.BuildCallbackUri(fileCallbackPath, BaseUrl);

        result.Should().NotStartWith("file://",
            "file:// URIs must never appear in the callback URL");
    }
}
