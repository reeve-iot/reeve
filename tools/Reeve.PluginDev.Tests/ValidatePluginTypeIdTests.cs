using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginDev;

namespace Reeve.PluginDev.Tests;

public sealed class ValidatePluginTypeIdTests : IDisposable
{
    private readonly string dir =
        Path.Combine(Path.GetTempPath(), "ValidatePluginTypeIdTests_" + Guid.NewGuid().ToString("N"));

    public ValidatePluginTypeIdTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private async Task<(int ExitCode, string Stdout)> RunValidateAsync(string pluginTypeId)
    {
        var manifestPath = Path.Combine(dir, "reeve-plugin.json");
        var dllPath = Path.Combine(dir, "Acme.Foo.dll");
        await File.WriteAllTextAsync(manifestPath, $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "Acme Foo",
              "dllAssetName": "Acme.Foo.dll",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        await File.WriteAllBytesAsync(dllPath, new byte[] { 0x4D, 0x5A });

        using var loggerFactory = new NullLoggerFactory();
        var captured = new StringWriter();
        var previous = Console.Out;
        Console.SetOut(captured);
        try
        {
            var exitCode = await ValidateCommand.RunAsync(
                new[] { "--manifest", manifestPath, "--dll", dllPath },
                NullLogger.Instance,
                loggerFactory);
            return (exitCode, captured.ToString());
        }
        finally
        {
            Console.SetOut(previous);
        }
    }

    [Theory]
    [InlineData(" acme.foo")]
    [InlineData("acme.foo ")]
    public async Task Validate_rejects_a_padded_pluginTypeId(string pluginTypeId)
    {
        var (exitCode, stdout) = await RunValidateAsync(pluginTypeId);

        exitCode.Should().Be(3, "3 is the tool's pre-flight-rejected code");
        stdout.Should().Contain("preflight_padded_plugin_type_id");
        stdout.Should().NotContain("preflight_assembly_unreadable");
    }

    [Theory]
    [InlineData("acme/coordinator")]
    [InlineData("acme.foo/")]
    public async Task Validate_rejects_a_pluginTypeId_containing_a_slash(string pluginTypeId)
    {
        var (exitCode, stdout) = await RunValidateAsync(pluginTypeId);

        exitCode.Should().Be(3, "3 is the tool's pre-flight-rejected code");
        stdout.Should().Contain("preflight_unroutable_plugin_type_id");
        stdout.Should().NotContain("preflight_assembly_unreadable");
    }

    [Theory]
    [InlineData("core:alerts")]
    [InlineData("acme:foo")]
    [InlineData("..")]
    public async Task Validate_rejects_a_pluginTypeId_that_claims_a_reserved_storage_namespace(string pluginTypeId)
    {
        var (exitCode, stdout) = await RunValidateAsync(pluginTypeId);

        exitCode.Should().Be(3, "3 is the tool's pre-flight-rejected code");
        stdout.Should().Contain("preflight_reserved_storage_namespace");
        stdout.Should().NotContain("preflight_assembly_unreadable");
    }

    [Fact]
    public async Task Validate_does_not_blame_the_identity_for_an_ordinary_id()
    {
        var (exitCode, stdout) = await RunValidateAsync("acme.foo");

        exitCode.Should().Be(3, "the stub DLL is still not a readable assembly");
        stdout.Should().Contain("preflight_assembly_unreadable");
        stdout.Should().NotContain("preflight_padded_plugin_type_id");
        stdout.Should().NotContain("preflight_unroutable_plugin_type_id");
        stdout.Should().NotContain("preflight_reserved_storage_namespace");
    }
}
