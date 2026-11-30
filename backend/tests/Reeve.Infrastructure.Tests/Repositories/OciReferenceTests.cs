using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Reeve.Application.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public class OciReferenceTests
{
    [Fact]
    public void Parses_host_repo_and_tag()
    {
        OciReference.TryParse("registry.example.com/acme/thermostat:1.4.2", out var r).Should().BeTrue();
        r.Registry.Should().Be("registry.example.com");
        r.Repository.Should().Be("acme/thermostat");
        r.Reference.Should().Be("1.4.2");
        r.IsDigest.Should().BeFalse();
        r.ManifestUrl.Should().Be("https://registry.example.com/v2/acme/thermostat/manifests/1.4.2");
    }

    [Fact]
    public void Parses_digest_reference()
    {
        OciReference.TryParse("ghcr.io/acme/widget@sha256:abc123", out var r).Should().BeTrue();
        r.IsDigest.Should().BeTrue();
        r.Reference.Should().Be("sha256:abc123");
    }

    [Fact]
    public void Defaults_tag_to_latest()
    {
        OciReference.TryParse("registry.example.com/ns/name", out var r).Should().BeTrue();
        r.Reference.Should().Be("latest");
    }

    [Fact]
    public void Handles_registry_with_port_and_nested_path()
    {
        OciReference.TryParse("registry.example.com:5000/grp/sub/name:2.0.0", out var r).Should().BeTrue();
        r.Registry.Should().Be("registry.example.com:5000");
        r.Repository.Should().Be("grp/sub/name");
        r.Reference.Should().Be("2.0.0");
    }

    [Fact]
    public void Localhost_uses_http_scheme()
    {
        OciReference.TryParse("localhost:5000/x/y:1", out var r).Should().BeTrue();
        r.Scheme.Should().Be("http");
    }

    [Theory]
    [InlineData("127.0.0.1:5000/x/y:1", "http")]
    [InlineData("localhost/x/y:1", "http")]
    [InlineData("localhost.attacker.com/x/y:1", "https")]
    [InlineData("registry.example.com/x/y:1", "https")]
    public void Scheme_only_downgrades_for_exact_loopback_host(string reference, string expectedScheme)
    {
        OciReference.TryParse(reference, out var r).Should().BeTrue();
        r.Scheme.Should().Be(expectedScheme);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("no-registry-component")]
    [InlineData("name-without-host:tag")]
    public void Rejects_invalid(string? input)
    {
        OciReference.TryParse(input, out _).Should().BeFalse();
    }

    [Fact]
    public void Plain_http_allowlist_downgrades_scheme_to_http()
    {
        var plainHttp = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "registry.example.com:5000" };
        OciReference.TryParse("registry.example.com:5000/reeve/spotify:1.0.0", plainHttp, out var r).Should().BeTrue();
        r.Scheme.Should().Be("http");
        r.ManifestUrl.Should().Be("http://registry.example.com:5000/v2/reeve/spotify/manifests/1.0.0");
    }

    [Fact]
    public void Plain_http_allowlist_only_matches_the_exact_host_and_port()
    {
        var plainHttp = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "registry.example.com:5000" };
        OciReference.TryParse("registry.example.com/reeve/spotify:1.0.0", plainHttp, out var r).Should().BeTrue();
        r.Scheme.Should().Be("https");
    }

    [Fact]
    public void Null_plain_http_set_keeps_the_loopback_default()
    {
        OciReference.TryParse("registry.example.com:5000/x/y:1", null, out var r).Should().BeTrue();
        r.Scheme.Should().Be("https");
    }
}
