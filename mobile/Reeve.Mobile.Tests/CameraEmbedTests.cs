using System.Net;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class CameraEmbedTests
{
    private static readonly Guid DeviceId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Theory]
    [InlineData("https://reeve.example", "https://reeve.example/embed/camera/11111111-2222-3333-4444-555555555555")]
    [InlineData("https://reeve.example/", "https://reeve.example/embed/camera/11111111-2222-3333-4444-555555555555")]
    [InlineData("http://10.0.2.2:8080", "http://10.0.2.2:8080/embed/camera/11111111-2222-3333-4444-555555555555")]
    public void The_address_appends_to_the_base_without_doubling_the_separator(string baseUrl, string expected)
    {
        CameraEmbed.BuildUrl(baseUrl, DeviceId).Should().Be(expected);
    }

    [Fact]
    public void A_base_url_carrying_a_path_prefix_keeps_it()
    {
        CameraEmbed.BuildUrl("https://host/reeve", DeviceId)
            .Should().Be("https://host/reeve/embed/camera/11111111-2222-3333-4444-555555555555");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("ftp://reeve.example")]
    public void An_address_that_is_not_a_web_url_is_refused(string baseUrl)
    {
        CameraEmbed.BuildUrl(baseUrl, DeviceId).Should().BeNull();
    }

    [Fact]
    public void The_session_cookie_is_readable_out_of_the_container_despite_HttpOnly()
    {
        var container = new CookieContainer();
        var baseUri = new Uri("https://reeve.example");
        container.Add(baseUri, new Cookie(SessionCookieDefaults.CookieName, "abc123", "/") { HttpOnly = true, Secure = true });

        CameraEmbed.BuildSessionCookie(container, "https://reeve.example")
            .Should().Be($"{SessionCookieDefaults.CookieName}=abc123; Path=/; HttpOnly; SameSite=Lax; Secure");
    }

    [Fact]
    public void A_cookie_bound_for_an_http_origin_does_not_carry_Secure()
    {
        var container = new CookieContainer();
        var baseUri = new Uri("http://10.0.2.2:8080");
        container.Add(baseUri, new Cookie(SessionCookieDefaults.CookieName, "abc123", "/") { HttpOnly = true });

        CameraEmbed.BuildSessionCookie(container, "http://10.0.2.2:8080")
            .Should().Be($"{SessionCookieDefaults.CookieName}=abc123; Path=/; HttpOnly; SameSite=Lax");
    }

    [Fact]
    public void No_session_means_no_cookie_rather_than_an_empty_one()
    {
        CameraEmbed.BuildSessionCookie(new CookieContainer(), "https://reeve.example").Should().BeNull();
    }

    [Fact]
    public void A_cookie_from_another_host_is_not_borrowed()
    {
        var container = new CookieContainer();
        container.Add(new Uri("https://other.example"), new Cookie(SessionCookieDefaults.CookieName, "abc123", "/"));

        CameraEmbed.BuildSessionCookie(container, "https://reeve.example").Should().BeNull();
    }

    [Fact]
    public void An_expiry_the_container_has_is_carried_over_so_the_webview_copy_dies_with_it()
    {
        var container = new CookieContainer();
        var baseUri = new Uri("https://reeve.example");
        var expires = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        container.Add(baseUri, new Cookie(SessionCookieDefaults.CookieName, "abc123", "/") { Secure = true, Expires = expires });

        CameraEmbed.BuildSessionCookie(container, "https://reeve.example")
            .Should().Contain("Expires=Wed, 02 Jan 2030 03:04:05 GMT");
    }
}
