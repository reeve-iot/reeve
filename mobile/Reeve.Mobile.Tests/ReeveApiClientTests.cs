using System.Net;
using System.Text;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class ReeveApiClientTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(responder(request));
        }
    }

    [Fact]
    public async Task UpdateMyLocationAsync_does_not_throw_when_the_server_returns_204_no_content()
    {
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var httpClient = new HttpClient(handler);
        var client = new ReeveApiClient(httpClient, new FakeSessionManager());
        var request = new UpdateUserLocationRequest(52.2297, 21.0122, null, 5, null, null, DateTimeOffset.UtcNow);

        var act = () => client.UpdateMyLocationAsync(request);

        await act.Should().NotThrowAsync();
        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Post);
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/api/locations/me");
    }

    [Fact]
    public async Task GetAuditEntriesAsync_reads_the_paginated_wrapper_and_returns_its_entries()
    {
        const string body = """
            {
              "entries": [
                { "id": "11111111-1111-1111-1111-111111111111", "userId": null, "eventType": "auth.login", "scope": "auth", "description": "signed in", "metadataJson": null, "createdAtUtc": "2026-07-18T10:00:00Z" }
              ],
              "page": 1,
              "pageSize": 50,
              "totalCount": 1
            }
            """;
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
        using var httpClient = new HttpClient(handler);
        var client = new ReeveApiClient(httpClient, new FakeSessionManager());

        var entries = await client.GetAuditEntriesAsync(new AuditLogFilter());

        entries.Should().ContainSingle();
        entries.Single().EventType.Should().Be("auth.login");
        handler.Requests[0].RequestUri!.AbsolutePath.Should().Be("/api/admin/audit");
    }

    [Fact]
    public async Task GetAuditEntriesAsync_returns_an_empty_collection_when_the_wrapper_entries_are_null()
    {
        const string body = """{ "entries": null, "page": 1, "pageSize": 50, "totalCount": 0 }""";
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
        using var httpClient = new HttpClient(handler);
        var client = new ReeveApiClient(httpClient, new FakeSessionManager());

        var entries = await client.GetAuditEntriesAsync(new AuditLogFilter());

        entries.Should().NotBeNull();
        entries.Should().BeEmpty();
    }

    [Fact]
    public async Task GetDevicesAsync_reads_a_lean_list_item_without_null_or_capability_rows()
    {
        const string body = """
            [{
              "id": "6a0043be-3d8c-46e8-87a1-2dcf8e1d50eb", "sourceId": "lamp-1", "friendlyName": "Bedside Lamp",
              "deviceType": "Light", "availability": "Online", "freshness": "fresh", "isControllable": true,
              "effectiveAccess": { "deviceId": "6a0043be-3d8c-46e8-87a1-2dcf8e1d50eb", "canView": true, "canControl": true,
                "resolutionSource": "RolePermissions", "isTimeRestricted": false, "isWithinAllowedWindow": true },
              "unmappedProperties": [],
              "availabilityDescriptor": { "deviceType": "Light", "capabilities": [
                { "key": "light.isOn", "kind": "Toggle", "controllable": true, "label": "Is on", "isCritical": false } ] },
              "canonicalState": { "light.isOn": { "kind": "Toggle", "toggle": true }, "light.brightness": null }
            }]
            """;
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
        using var httpClient = new HttpClient(handler);
        var client = new ReeveApiClient(httpClient, new FakeSessionManager());

        var device = (await client.GetDevicesAsync()).Single();

        device.Capabilities.Should().BeNull();
        device.UnmappedProperties.Should().BeEmpty();
        device.RoomId.Should().BeNull();
        device.LastSeenAtUtc.Should().BeNull();
        device.EffectiveAccess.OverrideMode.Should().BeNull();
        var isOn = device.AvailabilityDescriptor!.Capabilities.Single();
        isOn.Unit.Should().BeNull();
        isOn.AllowedTokens.Should().BeNull();
        device.CanonicalState!["light.isOn"]!.Toggle.Should().BeTrue();
        device.CanonicalState!["light.isOn"]!.Number.Should().BeNull();
        device.CanonicalState.Should().ContainKey("light.brightness").WhoseValue.Should().BeNull();
        handler.Requests[0].RequestUri!.PathAndQuery.Should().Be("/api/devices?view=lean");
    }
}
