using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginManifestHostsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "InstalledPluginManifestHostsTests_" + Guid.NewGuid().ToString("N"));
    public InstalledPluginManifestHostsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }
    private void Write(string json) => File.WriteAllText(Path.Combine(_dir, InstalledPluginManifest.FileName), json);

    [Fact] public void Http_outbound_without_hosts_is_tolerated_at_load_and_yields_deny_all()
    {
        Write("""{ "pluginTypeId": "acme.foo", "dllAssetName": "AcmeFoo.dll", "permissions": ["http.outbound"] }""");
        var m = InstalledPluginManifest.TryRead(_dir);
        m.Should().NotBeNull();
        m!.Permissions.Codes.Should().Contain("http.outbound");
        m.Permissions.Hosts.Should().BeEmpty();
    }

    [Fact] public void Valid_host_tokens_are_recovered_at_load()
    {
        Write("""{ "pluginTypeId": "acme.foo", "dllAssetName": "AcmeFoo.dll", "permissions": ["http.outbound"], "hosts": ["*.spotify.com","api.spotify.com"] }""");
        var m = InstalledPluginManifest.TryRead(_dir);
        m.Should().NotBeNull();
        m!.Permissions.Hosts.Should().BeEquivalentTo(new[] { "*.spotify.com", "api.spotify.com" });
    }

    [Fact] public void Malformed_hosts_axis_is_skipped_not_rejected_at_load()
    {
        Write("""{ "pluginTypeId": "acme.foo", "dllAssetName": "AcmeFoo.dll", "permissions": ["http.outbound"], "hosts": "not-an-array" }""");
        var m = InstalledPluginManifest.TryRead(_dir);
        m.Should().NotBeNull();
        m!.Permissions.Hosts.Should().BeEmpty();
    }
}
