using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Api.IntegrationTests;

public sealed class EgressContractsTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void EgressAllowlistEntryResponse_serializes_kind_and_source_as_camelCase_strings()
    {
        var dto = new EgressAllowlistEntryResponse(
            Guid.NewGuid(), "Host", "*.example.com", true, "note", "config", null, DateTimeOffset.UnixEpoch);
        var json = JsonSerializer.Serialize(dto, Web);
        json.Should().Contain("\"kind\":\"Host\"");
        json.Should().Contain("\"source\":\"config\"");
    }

    [Fact]
    public void CreateEgressAllowlistRequest_roundtrips_entries_array()
    {
        var request = new CreateEgressAllowlistRequest([new EgressAllowlistEntryInput("Host", "*.example.com", null)]);
        var back = JsonSerializer.Deserialize<CreateEgressAllowlistRequest>(JsonSerializer.Serialize(request, Web), Web);
        back!.Entries.Should().ContainSingle().Which.Pattern.Should().Be("*.example.com");
    }

    [Fact]
    public void PaginatedBlockedEgressResponse_exposes_paging_and_all_event_fields()
    {
        var entry = new BlockedEgressEntryResponse(
            Guid.NewGuid(), "h", 443, "https", "1.2.3.4", "HostNotAllowlisted", "core:webhook",
            null, null, null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 3);
        var page = new PaginatedBlockedEgressResponse([entry], 1, 50, 1);
        page.TotalCount.Should().Be(1);
        page.Entries.Should().ContainSingle().Which.Reason.Should().Be("HostNotAllowlisted");
    }
}
