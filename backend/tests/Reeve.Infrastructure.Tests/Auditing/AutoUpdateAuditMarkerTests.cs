using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Auditing;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Auditing;

public sealed class AutoUpdateAuditMarkerTests
{
    private static JsonElement Metadata(AuditEntry entry)
    {
        var row = AuditWriter.Entity(entry, DateTimeOffset.UnixEpoch);
        return JsonDocument.Parse(row.MetadataJson ?? "null").RootElement.Clone();
    }

    [Fact]
    public void A_row_written_during_an_auto_update_carries_the_marker_beside_its_own_fields()
    {
        using (AutoUpdateAuditScope.Enter())
        {
            var metadata = Metadata(new AuditEntry(Guid.NewGuid(), "plugin.install.started", "PluginRepositoryRelease", Guid.NewGuid(),
                new { Slug = "acme", Version = "1.2.0" }));

            metadata.GetProperty("autoUpdate").GetBoolean().Should().BeTrue();
            metadata.GetProperty("Slug").GetString().Should().Be("acme");
            metadata.GetProperty("Version").GetString().Should().Be("1.2.0");
        }
    }

    [Fact]
    public void A_row_without_metadata_written_during_an_auto_update_carries_only_the_marker()
    {
        using (AutoUpdateAuditScope.Enter())
        {
            var metadata = Metadata(new AuditEntry(Guid.NewGuid(), "secrets.bind", "PluginInstance"));

            metadata.GetProperty("autoUpdate").GetBoolean().Should().BeTrue();
        }
    }

    [Fact]
    public void A_row_written_outside_an_auto_update_carries_no_marker()
    {
        using (AutoUpdateAuditScope.Enter())
        {
        }

        var metadata = Metadata(new AuditEntry(Guid.NewGuid(), "plugin.install.started", "PluginRepositoryRelease", Guid.NewGuid(),
            new { Slug = "acme" }));

        metadata.TryGetProperty("autoUpdate", out _).Should().BeFalse();
    }
}
