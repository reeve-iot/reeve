using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class SsrfGuardIpClassifierTests
{
    private readonly SsrfGuard _guard = CreateGuard();

    private static SsrfGuard CreateGuard(TestAllowlist? options = null)
    {
        var raw = options ?? new TestAllowlist();
        return new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None, allowlistProvider: TestEgressAllowlistProvider.FromOptions(raw));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.2")]
    [InlineData("127.255.255.255")]
    public void IsBlockedAddress_IPv4Loopback_ReturnsTrue(string ip)
    {
        _guard.IsBlockedAddress(IPAddress.Parse(ip)).Should().BeTrue();
    }

    [Fact]
    public void IsBlockedAddress_IPv6Loopback_ReturnsTrue()
    {
        _guard.IsBlockedAddress(IPAddress.Parse("::1")).Should().BeTrue();
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.0.1")]
    [InlineData("192.168.255.255")]
    public void IsBlockedAddress_PrivateRfc1918_ReturnsTrue(string ip)
    {
        _guard.IsBlockedAddress(IPAddress.Parse(ip)).Should().BeTrue();
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("169.254.0.1")]
    [InlineData("192.0.0.192")]
    [InlineData("168.63.129.16")]
    [InlineData("240.0.0.1")]
    public void IsBlockedAddress_LinkLocal_metadata_and_reserved_IPv4_ReturnsTrue(string ip)
    {
        _guard.IsBlockedAddress(IPAddress.Parse(ip)).Should().BeTrue();
    }

    [Theory]
    [InlineData("fc00::1")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    [InlineData("ff02::1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fd20:ce::254")]
    public void IsBlockedAddress_IPv6Private_ReturnsTrue(string ip)
    {
        _guard.IsBlockedAddress(IPAddress.Parse(ip)).Should().BeTrue();
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("93.184.216.34")]
    [InlineData("172.32.0.1")]
    [InlineData("192.169.0.1")]
    [InlineData("11.0.0.1")]
    public void IsBlockedAddress_PublicAddress_ReturnsFalse(string ip)
    {
        _guard.IsBlockedAddress(IPAddress.Parse(ip)).Should().BeFalse();
    }

    [Theory]
    [InlineData("::1%1", true)]
    [InlineData("::%1", true)]
    [InlineData("::", true)]
    [InlineData("::ffff:127.0.0.1%1", true)]
    [InlineData("fe80::1%2", true)]
    [InlineData("::7f00:1", true)]
    [InlineData("64:ff9b::a9fe:a9fe", true)]
    [InlineData("64:ff9b:1::c0a8:114", true)]
    [InlineData("2002:c0a8:114::1", true)]
    [InlineData("224.0.0.251", true)]
    [InlineData("2001:db8::1%1", false)]
    [InlineData("64:ff9b::5db8:d822", false)]
    [InlineData("64:ff9b:1:808:8:800::", false)]
    [InlineData("64:ff9b:1:0:1:203:a00:0", false)]
    [InlineData("2002:5db8:d822::1", false)]
    [InlineData("::5db8:d822", false)]
    public void An_address_is_judged_by_its_bits_not_its_zone_or_its_IPv4_wrapping(string ip, bool blocked)
    {
        _guard.IsBlockedAddress(IPAddress.Parse(ip)).Should().Be(blocked);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void An_operator_listed_address_exempts_the_same_address_with_a_zone(bool listed, bool blocked)
    {
        var options = new TestAllowlist();
        if (listed)
            options.AllowedAddresses.Add(IPAddress.IPv6Loopback);

        CreateGuard(options).IsBlockedAddress(IPAddress.Parse("::1%1")).Should().Be(blocked);
    }

    [Fact]
    public void IsBlockedAddress_IPv6Public_ReturnsFalse()
    {
        _guard.IsBlockedAddress(IPAddress.Parse("2001:db8::1")).Should().BeFalse();
    }
}

public sealed class SsrfGuardUrlValidatorTests
{
    private readonly SsrfGuard _guard = CreateGuard();

    private static SsrfGuard CreateGuard(TestAllowlist? options = null)
    {
        var raw = options ?? new TestAllowlist();
        return new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None, allowlistProvider: TestEgressAllowlistProvider.FromOptions(raw));
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/file")]
    [InlineData("gopher://example.com/")]
    [InlineData("dict://example.com/")]
    [InlineData("ldap://example.com/")]
    [InlineData("smtp://example.com/")]
    public void ValidateUrl_NonHttpScheme_Throws(string url)
    {
        var act = () => _guard.ValidateUrl(url);
        act.Should().Throw<SsrfBlockedException>().WithMessage("*scheme*");
    }

    [Theory]
    [InlineData("http://user:pass@example.com/")]
    [InlineData("https://attacker@example.com/")]
    public void ValidateUrl_EmbeddedCredentials_Throws(string url)
    {
        var act = () => _guard.ValidateUrl(url);
        act.Should().Throw<SsrfBlockedException>().WithMessage("*credentials*");
    }

    [Theory]
    [InlineData("https://example.com/api")]
    [InlineData("http://example.com/")]
    [InlineData("https://api.github.com/repos/owner/repo")]
    public void ValidateUrl_PublicHttpsUrl_DoesNotThrow(string url)
    {
        var act = () => _guard.ValidateUrl(url);
        act.Should().NotThrow();
    }

    [Fact]
    public void ValidateUrl_HostInAllowlist_DoesNotThrow()
    {
        var options = new TestAllowlist { AllowedHosts = ["my-internal-git.local"] };
        var guard = CreateGuard(options);

        var act = () => guard.ValidateUrl("https://my-internal-git.local/raw/{branch}/{path}");
        act.Should().NotThrow();
    }

    [Fact]
    public void ValidateUrl_HostNotInAllowlist_Throws()
    {
        var options = new TestAllowlist { AllowedHosts = ["allowed.example.com"] };
        var guard = CreateGuard(options);

        var act = () => guard.ValidateUrl("https://other.example.com/");
        act.Should().Throw<SsrfBlockedException>().WithMessage("*allowlist*");
    }

    [Fact]
    public void ValidateUrl_HostInAllowlist_IsCaseInsensitive()
    {
        var options = new TestAllowlist { AllowedHosts = ["My-Internal-Git.Local"] };
        var guard = CreateGuard(options);

        var act = () => guard.ValidateUrl("https://my-internal-git.local/raw/main/index.json");
        act.Should().NotThrow();
    }

    [Fact]
    public void AllowedPrivateHosts_DoNotMakeValidateUrlStrict()
    {
        var options = new TestAllowlist { AllowedPrivateHosts = ["host.docker.internal"] };
        var guard = CreateGuard(options);

        var act = () => guard.ValidateUrl("https://anything.example.com/");
        act.Should().NotThrow();
    }
}

public sealed class SsrfGuardHostAllowlistTests
{
    private static SsrfGuard CreateGuard(TestAllowlist options) =>
        new(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None, allowlistProvider: TestEgressAllowlistProvider.FromOptions(options));

    [Fact]
    public void IsHostAllowed_HostInAllowlist_ReturnsTrue()
    {
        var guard = CreateGuard(new TestAllowlist { AllowedHosts = ["gitlab.example.com"] });

        guard.IsHostAllowed("gitlab.example.com").Should().BeTrue();
    }

    [Fact]
    public void IsHostAllowed_HostInAllowlist_IsCaseInsensitive()
    {
        var guard = CreateGuard(new TestAllowlist { AllowedHosts = ["GitLab.Example.COM"] });

        guard.IsHostAllowed("gitlab.example.com").Should().BeTrue();
    }

    [Fact]
    public void IsHostAllowed_HostNotInAllowlist_ReturnsFalse()
    {
        var guard = CreateGuard(new TestAllowlist { AllowedHosts = ["gitlab.example.com"] });

        guard.IsHostAllowed("evil.example.com").Should().BeFalse();
    }

    [Fact]
    public void IsHostAllowed_EmptyAllowlist_ReturnsFalse()
    {
        var guard = CreateGuard(new TestAllowlist());

        guard.IsHostAllowed("evil.example.com").Should().BeFalse();
    }

    [Fact]
    public void IsHostAllowed_HostInAllowedPrivateHosts_ReturnsTrue()
    {
        var guard = CreateGuard(new TestAllowlist { AllowedPrivateHosts = ["host.docker.internal"] });

        guard.IsHostAllowed("host.docker.internal").Should().BeTrue();
    }
}

public sealed class GuardedHandlerConnectBlockTests
{
    private static SsrfGuard CreateGuard()
    {
        var raw = new TestAllowlist();
        return new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None, allowlistProvider: TestEgressAllowlistProvider.FromOptions(raw));
    }

    private static HttpClient CreateGuardedClient()
    {
        var guard = CreateGuard();
        var handler = guard.CreateGuardedHandler(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    [Theory]
    [InlineData("http://127.0.0.1:5432")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://10.0.0.1")]
    public async Task GuardedHandler_PrivateOrMetadataAddress_IsBlocked(string url)
    {
        using var client = CreateGuardedClient();

        var act = () => client.GetAsync(url, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<Exception>(
            because: $"connection to {url} must be blocked by the SSRF guard");

        ex.Which.Should().Match<Exception>(e =>
            e is SsrfBlockedException ||
            e is HttpRequestException ||
            e is TaskCanceledException,
            because: "the SSRF guard should cause a non-success exception");
    }

    [Fact]
    public async Task GuardedHandler_FileScheme_IsBlockedByUriValidation()
    {
        using var client = CreateGuardedClient();

        var act = () => client.GetAsync("file:///etc/passwd", CancellationToken.None);
        await act.Should().ThrowAsync<Exception>(
            because: "file:// URIs are not supported by HttpClient and must never reach the filesystem");
    }
}

public sealed class SsrfGuardWildcardPatternTests
{
    private static SsrfGuard CreateGuard(TestAllowlist options) =>
        new(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None, allowlistProvider: TestEgressAllowlistProvider.FromOptions(options));

    [Theory]
    [InlineData("*.example.com",     "https://foo.example.com/path")]
    [InlineData("**.example.com",    "https://a.b.example.com/path")]
    [InlineData("*.example.com:443", "https://foo.example.com/path")]
    [InlineData("*.example.com:*",   "https://foo.example.com:9000/path")]
    public void ValidateUrl_WildcardPattern_MatchingHost_DoesNotThrow(string pattern, string url)
    {
        var guard = CreateGuard(new TestAllowlist { AllowedHosts = [pattern] });
        var act = () => guard.ValidateUrl(url);
        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("*.example.com",      "https://a.b.example.com/path")]
    [InlineData("*.example.com",      "https://example.com/path")]
    [InlineData("**.example.com",     "https://example.com/path")]
    [InlineData("*.example.com:8080", "https://foo.example.com/path")]
    public void ValidateUrl_WildcardPattern_NonMatchingHost_Throws(string pattern, string url)
    {
        var guard = CreateGuard(new TestAllowlist { AllowedHosts = [pattern] });
        var act = () => guard.ValidateUrl(url);
        act.Should().Throw<SsrfBlockedException>().WithMessage("*allowlist*");
    }

    [Theory]
    [InlineData("*.example.com",      "foo.example.com", true)]
    [InlineData("*.example.com",      "a.b.example.com", false)]
    [InlineData("**.example.com",     "a.b.example.com", true)]
    [InlineData("*.example.com:8080", "foo.example.com", true)]
    public void IsHostAllowed_WildcardPattern_ReturnsExpected(string pattern, string host, bool expected)
    {
        var guard = CreateGuard(new TestAllowlist { AllowedHosts = [pattern] });
        guard.IsHostAllowed(host).Should().Be(expected);
    }
}

public sealed class SsrfGuardDynamicSnapshotTests
{
    private static SsrfGuard GuardWith(TestEgressAllowlistProvider provider) =>
        new(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None, allowlistProvider: provider);

    [Fact]
    public void ValidateUrl_HonorsSnapshotSwap_WithoutReconstruction()
    {
        var provider = new TestEgressAllowlistProvider(
            TestEgressAllowlistProvider.BuildSnapshot(new TestAllowlist { AllowedHosts = ["allowed.example.com"] }));
        var guard = GuardWith(provider);

        var allow = () => guard.ValidateUrl("https://allowed.example.com/x");
        allow.Should().NotThrow();

        provider.Current = TestEgressAllowlistProvider.BuildSnapshot(
            new TestAllowlist { AllowedHosts = ["other.example.com"] });

        var deny = () => guard.ValidateUrl("https://allowed.example.com/x");
        deny.Should().Throw<SsrfBlockedException>()
            .Which.Reason.Should().Be(SsrfBlockReason.HostNotAllowlisted);
    }

    [Fact]
    public void IsHostAllowed_HonorsSnapshotSwap()
    {
        var provider = new TestEgressAllowlistProvider(TestEgressAllowlistProvider.Empty);
        var guard = GuardWith(provider);

        guard.IsHostAllowed("lan.internal").Should().BeFalse();

        provider.Current = TestEgressAllowlistProvider.BuildSnapshot(
            new TestAllowlist { AllowedPrivateHosts = ["lan.internal"] });

        guard.IsHostAllowed("lan.internal").Should().BeTrue();
    }

    [Fact]
    public void IsBlockedAddress_HonorsSnapshotSwap()
    {
        var provider = new TestEgressAllowlistProvider(TestEgressAllowlistProvider.Empty);
        var guard = GuardWith(provider);
        var addr = System.Net.IPAddress.Parse("10.1.2.3");

        guard.IsBlockedAddress(addr).Should().BeTrue();

        provider.Current = TestEgressAllowlistProvider.BuildSnapshot(
            new TestAllowlist { AllowedAddresses = [addr] });

        guard.IsBlockedAddress(addr).Should().BeFalse();
    }
}

public sealed class SsrfGuardBlockReasonTests
{
    private static SsrfGuard CreateGuard(TestAllowlist? options = null)
    {
        var raw = options ?? new TestAllowlist();
        return new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None, allowlistProvider: TestEgressAllowlistProvider.FromOptions(raw));
    }

    private static SsrfBlockedException? FindSsrf(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is SsrfBlockedException s) return s;
        return null;
    }

    [Fact]
    public void ValidateUrl_NotAbsoluteUri_SetsReason()
    {
        var act = () => CreateGuard().ValidateUrl("relative/path");
        act.Should().Throw<SsrfBlockedException>()
            .Which.Reason.Should().Be(SsrfBlockReason.NotAbsoluteUri);
    }

    [Fact]
    public void ValidateUrl_NonHttpScheme_SetsReasonHostPort()
    {
        var act = () => CreateGuard().ValidateUrl("ftp://files.example.com:21/x");
        var ex = act.Should().Throw<SsrfBlockedException>().Which;
        ex.Reason.Should().Be(SsrfBlockReason.NonHttpScheme);
        ex.Host.Should().Be("files.example.com");
        ex.Port.Should().Be(21);
        ex.ResolvedIp.Should().BeNull();
    }

    [Fact]
    public void ValidateUrl_EmbeddedCredentials_SetsReason()
    {
        var act = () => CreateGuard().ValidateUrl("https://user:pass@example.com/");
        act.Should().Throw<SsrfBlockedException>()
            .Which.Reason.Should().Be(SsrfBlockReason.EmbeddedCredentials);
    }

    [Fact]
    public void ValidateUrl_HostNotAllowlisted_SetsReasonHostPort()
    {
        var guard = CreateGuard(new TestAllowlist { AllowedHosts = ["allowed.example.com"] });
        var act = () => guard.ValidateUrl("https://blocked.example.com/x");
        var ex = act.Should().Throw<SsrfBlockedException>().Which;
        ex.Reason.Should().Be(SsrfBlockReason.HostNotAllowlisted);
        ex.Host.Should().Be("blocked.example.com");
        ex.Port.Should().Be(443);
    }

    [Fact]
    public async Task ConnectCallback_PrivateIp_SetsBlockedPrivateIpReasonHostPortIp()
    {
        var guard = CreateGuard();
        using var client = new HttpClient(
            guard.CreateGuardedHandler(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)))
        {
            Timeout = TimeSpan.FromSeconds(5),
        };

        var act = () => client.GetAsync("http://127.0.0.1:5555/", CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        var ssrf = FindSsrf(thrown);
        ssrf.Should().NotBeNull("the guard blocks loopback at connect time before any socket connect");
        ssrf!.Reason.Should().Be(SsrfBlockReason.BlockedPrivateIp);
        ssrf.Host.Should().Be("127.0.0.1");
        ssrf.Port.Should().Be(5555);
        ssrf.ResolvedIp.Should().Be(System.Net.IPAddress.Loopback);
    }
}
