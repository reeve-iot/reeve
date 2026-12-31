using System;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class PluginRepositoryReleaseTests
{
    private const string Stored = """{"version": "1.0.0", "sha256": "abc"}""";

    private static readonly DateTimeOffset At = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

    private static PluginRepositoryRelease Release() =>
        new(Guid.NewGuid(), Guid.NewGuid(), "1.0.0", At, Stored, "https://example.com/old.dll", "abc", false, At);

    [Fact]
    public void An_update_with_the_same_manifest_document_keeps_the_stored_text_and_takes_the_other_fields()
    {
        var release = Release();

        release.Update("""{"sha256":"abc","version":"1.0.0"}""", "https://example.com/new.dll", "abc", At, isYanked: false);

        release.ManifestJson.Should().Be(Stored);
        release.AssetDownloadUrl.Should().Be("https://example.com/new.dll");
    }

    [Fact]
    public void An_update_with_a_changed_manifest_takes_the_new_text()
    {
        const string changed = """{"sha256":"abc","version":"1.0.1"}""";
        var release = Release();

        release.Update(changed, "https://example.com/old.dll", "abc", At, isYanked: false);

        release.ManifestJson.Should().Be(changed);
    }
}
