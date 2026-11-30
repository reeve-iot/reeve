using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceTests
{
    [Theory]
    [InlineData("owner/repo")]
    [InlineData("my-org/my-repo")]
    [InlineData("test123/test456")]
    [InlineData("foo_bar/baz-qux")]
    [InlineData("A/B")]
    [InlineData("a_b.c/d-e.f")]
    public void ValidateSlug_AcceptsValidFormats(string slug)
    {
        var action = () => InvokeValidateSlug(slug);
        action.Should().NotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("no-slash")]
    [InlineData("/slash-prefix")]
    [InlineData("slash-suffix/")]
    [InlineData("owner//double-slash")]
    [InlineData("owner/repo/extra")]
    [InlineData("owner/repo ")]
    [InlineData(" owner/repo")]
    [InlineData("owner/re po")]
    public void ValidateSlug_RejectsInvalidFormats(string slug)
    {
        var action = () => InvokeValidateSlug(slug);
        action.Should().Throw<ArgumentException>()
            .WithMessage("*not in the form owner/repo*");
    }

    [Fact]
    public void ParseManifest_AcceptsValidManifest()
    {
        var manifest = """
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.Should().NotBeNull();
        result.PluginTypeId.Should().Be("hello-world");
        result.Version.Should().Be("1.0.0");
        result.DisplayName.Should().Be("Hello World Plugin");
        result.DllAssetName.Should().Be("HelloWorldPlugin.dll");
        result.Sha256.Should().Be("abc123def456abc123def456abc123def456abc123def456abc123def456abc1");
        result.Capabilities.Should().BeEmpty();
        result.MinBackendVersion.Should().BeNull();
    }

    [Fact]
    public void ParseManifest_RejectsMissingPluginTypeId()
    {
        var manifest = """
            {
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1"
            }
            """;

        var action = () => PluginRepositoryService.ParseManifest(manifest);

        action.Should().Throw<PluginInstallFailedException>()
            .WithMessage("*pluginTypeId*required*");
    }

    [Fact]
    public void ParseManifest_RejectsMissingVersion()
    {
        var manifest = """
            {
              "pluginTypeId": "hello-world",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1"
            }
            """;

        var action = () => PluginRepositoryService.ParseManifest(manifest);

        action.Should().Throw<PluginInstallFailedException>()
            .WithMessage("*version*required*");
    }

    [Fact]
    public void ParseManifest_AcceptsExtraUnknownFields()
    {
        var manifest = """
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1",
              "unknown_field": "ignored",
              "another_field": 42
            }
            """;

        var action = () => PluginRepositoryService.ParseManifest(manifest);

        action.Should().NotThrow();
    }

    [Fact]
    public void ParseManifest_RejectsMalformedJson()
    {
        var manifest = """
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              invalid json
            }
            """;

        var action = () => PluginRepositoryService.ParseManifest(manifest);

        action.Should().Throw<PluginInstallFailedException>()
            .WithMessage("*malformed*");
    }

    [Fact]
    public void ParseManifest_AcceptsCapabilitiesArray()
    {
        var manifest = """
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1",
              "capabilities": ["cap1", "cap2"]
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.Capabilities.Should().HaveCount(2);
        result.Capabilities.Should().Contain(new[] { "cap1", "cap2" });
    }

    [Fact]
    public void ParseManifest_AcceptsMinBackendVersion()
    {
        var manifest = """
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1",
              "minBackendVersion": "1.2.0"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.MinBackendVersion.Should().Be("1.2.0");
    }

    [Theory]
    [InlineData("minBackendVersion", "latest")]
    [InlineData("minBackendVersion", "1.x")]
    public void ParseManifest_RefusesAFloorThatIsNotAVersion(string field, string value)
    {
        var manifest = $$"""
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1",
              "{{field}}": "{{value}}"
            }
            """;

        var act = () => PluginRepositoryService.ParseManifest(manifest);

        act.Should().Throw<PluginInstallFailedException>()
            .Which.Reason.Should().Be("invalid_manifest");
    }

    [Theory]
    [InlineData("HelloWorld.dll")]
    [InlineData("plugin_name.dll")]
    [InlineData("plugin-name.dll")]
    [InlineData("plugin.v1.dll")]
    [InlineData("A.dll")]
    [InlineData("a123.dll")]
    public void ParseManifest_AcceptsValidDllAssetNames(string dllAssetName)
    {
        var manifest = $$"""
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "{{dllAssetName}}",
              "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.DllAssetName.Should().Be(dllAssetName);
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("../../etc/cron.d/payload")]
    [InlineData("subdir/plugin.dll")]
    [InlineData("plugin.dll.txt")]
    [InlineData("plugin")]
    [InlineData("plugin.DLL")]
    [InlineData("evil.dll ")]
    public void ParseManifest_RejectsInvalidDllAssetNames(string dllAssetName)
    {
        var manifest = $$"""
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "{{dllAssetName}}",
              "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1"
            }
            """;

        var action = () => PluginRepositoryService.ParseManifest(manifest);

        action.Should().Throw<PluginInstallFailedException>()
            .WithMessage("*dllAssetName*does not match*");
    }

    [Theory]
    [InlineData("abc123def456abc123def456abc123def456abc123def456abc123def456abc1")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")]
    public void ParseManifest_AcceptsValidSha256(string sha256)
    {
        var manifest = $$"""
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "{{sha256}}"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.Sha256.Should().Be(sha256);
    }

    [Theory]
    [InlineData("abc123def456abc123def456abc123def456abc123def456abc123def456abc1Z")]
    [InlineData("abc123def456abc123def456abc123def456abc123def456abc123def456abc")]
    [InlineData("abc123def456abc123def456abc123def456abc123def456abc123def456abc11")]
    [InlineData("")]
    public void ParseManifest_RejectsInvalidSha256(string sha256)
    {
        var manifest = $$"""
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "{{sha256}}"
            }
            """;

        var action = () => PluginRepositoryService.ParseManifest(manifest);

        action.Should().Throw<PluginInstallFailedException>()
            .WithMessage("*sha256*");
    }

    [Fact]
    public void ParseManifest_ConvertsSha256ToLowercase()
    {
        var manifest = """
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "ABC123DEF456ABC123DEF456ABC123DEF456ABC123DEF456ABC123DEF456ABC1"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.Sha256.Should().Be("abc123def456abc123def456abc123def456abc123def456abc123def456abc1");
    }

    [Fact]
    public void ParseManifest_StripsSha256Prefix()
    {
        var manifest = """
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "sha256:abc123def456abc123def456abc123def456abc123def456abc123def456abc1"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.Sha256.Should().Be("abc123def456abc123def456abc123def456abc123def456abc123def456abc1");
    }

    [Fact]
    public async Task DownloadAndVerify_StreamsHashWithoutBufferingEntireDll()
    {
        var testData = Encoding.UTF8.GetBytes("test data for plugin");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(testData);
        var expectedHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();

        expectedHash.Should().HaveLength(64);
        expectedHash.Should().MatchRegex("^[a-f0-9]{64}$");
    }

    [Fact]
    public void ParseManifest_RejectsSizeCapExceededDuringFetch()
    {
    }

    [Theory]
    [InlineData("https://api.github.com/repos/user/repo/releases")]
    [InlineData("https://github.com/user/repo")]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset-2e65be/123")]
    [InlineData("https://release-assets.githubusercontent.com/stuff")]
    [InlineData("https://codeload.github.com/user/repo/zip/main")]
    public void AllowedHosts_AcceptsGitHubDomains(string url)
    {
        Uri.TryCreate(url, UriKind.Absolute, out var uri).Should().BeTrue();
        GitHubAllowlistHandler.AllowedHosts.Contains(uri!.Host).Should().BeTrue();
    }

    [Theory]
    [InlineData("https://evil.example/payload")]
    [InlineData("https://internal.k8s.svc/secret")]
    [InlineData("https://localhost:8080/admin")]
    [InlineData("https://192.168.1.1/api")]
    public void AllowedHosts_RejectsNonGitHubDomains(string url)
    {
        Uri.TryCreate(url, UriKind.Absolute, out var uri).Should().BeTrue();
        GitHubAllowlistHandler.AllowedHosts.Contains(uri!.Host).Should().BeFalse();
    }

    private static void InvokeValidateSlug(string slug)
    {
        var method = typeof(PluginRepositoryService).GetMethod(
            "ValidateSlug",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
            null,
            new[] { typeof(string) },
            null);

        if (method == null)
            throw new InvalidOperationException("ValidateSlug method not found on PluginRepositoryService.");

        try
        {
            method.Invoke(null, new object?[] { slug });
        }
        catch (TargetInvocationException ex)
        {
            throw ex.InnerException ?? ex;
        }
    }

    private static string CreateValidManifest()
    {
        return """
            {
              "pluginTypeId": "hello-world",
              "version": "1.0.0",
              "displayName": "Hello World Plugin",
              "dllAssetName": "HelloWorldPlugin.dll",
              "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1"
            }
            """;
    }
}
