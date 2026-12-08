using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Devices;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DeviceListContractApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly ITestOutputHelper output;

    public DeviceListContractApiTests(ReeveApiFactory factory, ITestOutputHelper output)
    {
        this.factory = factory;
        this.output = output;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => client.Dispose();

    [Fact]
    public async Task The_default_list_is_the_full_summary_as_written_before_the_lean_view_existed()
    {
        await factory.SeedHouseholdMemberAsync();
        await SeedDemoShapedHomeAsync(8);

        var body = await client.GetStringAsync("api/devices");

        body.Should().Be(await FullSummaryJsonAsync(), "clients built before the lean view parse only this shape");
        var item = JsonNode.Parse(body)!.AsArray()[0]!.AsObject();
        item["capabilities"]!.AsArray().Should().NotBeEmpty();
        item.ContainsKey("categoryId").Should().BeTrue();
        item["categoryId"].Should().BeNull();
    }

    [Fact]
    public async Task The_OpenAPI_document_describes_the_view_parameter_and_the_lean_item()
    {
        using var spec = JsonDocument.Parse(await client.GetStringAsync("/swagger/reeve/swagger.json"));
        var operation = spec.RootElement.GetProperty("paths").GetProperty("/api/devices").GetProperty("get");

        var view = operation.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "view");
        view.GetProperty("in").GetString().Should().Be("query");
        view.GetProperty("description").GetString().Should().Contain("lean");
        operation.GetProperty("responses").GetProperty("200").GetProperty("description").GetString().Should().Contain("lean");
        operation.GetProperty("responses").TryGetProperty("400", out _).Should().BeTrue();
    }

    [Fact]
    public async Task An_unknown_view_is_refused()
    {
        await factory.SeedHouseholdMemberAsync();

        using var response = await client.GetAsync("api/devices?view=compact");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Lean_list_items_carry_no_capability_rows_and_no_nulls_while_the_detail_keeps_them()
    {
        await factory.SeedHouseholdMemberAsync();
        var devices = await SeedDemoShapedHomeAsync(44);
        var withRawProperties = devices.First(d => d.HasRawProperties).Id;

        var listBody = await client.GetStringAsync("api/devices?view=lean");
        var items = JsonNode.Parse(listBody)!.AsArray();

        items.Should().HaveCount(44);
        foreach (var item in items.Select(i => i!.AsObject()))
        {
            item.ContainsKey("capabilities").Should().BeFalse();
            item.ContainsKey("categoryId").Should().BeFalse();
            item.ContainsKey("locationSubject").Should().BeFalse();
            item["unmappedProperties"]!.AsArray().Should().BeEmpty();
            item["isControllable"]!.GetValue<bool>().Should().BeTrue("a controllable capability row still decides it");
            item["availabilityDescriptor"]!["capabilities"]!.AsArray().Should().NotBeEmpty();
            NullPropertyPaths(item, "$").Should().BeEmpty();
        }

        var detail = JsonNode.Parse(await client.GetStringAsync($"api/devices/{withRawProperties}"))!.AsObject();
        detail["capabilities"]!.AsArray().Should().NotBeEmpty();
        detail["unmappedProperties"]!.AsArray().Should().NotBeEmpty();
        detail.ContainsKey("categoryId").Should().BeTrue("the detail's shape is unchanged");

        var fullBytes = System.Text.Encoding.UTF8.GetByteCount(await client.GetStringAsync("api/devices"));
        output.WriteLine($"GET /api/devices ({items.Count} devices): default {fullBytes} B, view=lean {System.Text.Encoding.UTF8.GetByteCount(listBody)} B");
    }

    private static IEnumerable<string> NullPropertyPaths(JsonNode? node, string path) => node switch
    {
        JsonObject obj => obj.SelectMany(p => p.Value is null
            ? path.EndsWith(".canonicalState", StringComparison.Ordinal) ? [] : [$"{path}.{p.Key}"]
            : NullPropertyPaths(p.Value, $"{path}.{p.Key}")),
        JsonArray array => array.SelectMany((child, i) => NullPropertyPaths(child, $"{path}[{i}]")),
        _ => [],
    };

    private async Task<string> FullSummaryJsonAsync()
    {
        using var scope = factory.Services.CreateScope();
        var summaries = await scope.ServiceProvider.GetRequiredService<IDeviceService>().GetTypedDevicesAsync(TestAuthHandler.UserId);
        var mvcOptions = scope.ServiceProvider.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        return JsonSerializer.Serialize(summaries, mvcOptions);
    }

    private sealed record SeededDevice(Guid Id, bool HasRawProperties);

    private async Task<IReadOnlyList<SeededDevice>> SeedDemoShapedHomeAsync(int count)
    {
        var seeded = new List<SeededDevice>();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            IReadOnlyList<CanonicalUnmappedProperty>? raw = i % 4 == 0
                ?
                [
                    new("vendor_mode", UnmappedPropertyValueType.String, "eco", "Vendor mode", Writable: true),
                    new("link_quality", UnmappedPropertyValueType.Number, "112", "Link quality"),
                ]
                : null;
            CanonicalDevice canonical = (i % 4) switch
            {
                0 => new SensorDevice(id, $"sensor-{i}", $"Sensor {i}", true, now, Temperature: 21.5, Humidity: 48, BatteryLevel: 80, BatteryLow: false, UnmappedProperties: raw),
                1 => new LightDevice(id, $"light-{i}", $"Light {i}", true, now, IsOn: true, Brightness: 70, ColorTemperature: 3000),
                2 => new SwitchDevice(id, $"switch-{i}", $"Switch {i}", true, now, [new SwitchChannel(1, true), new SwitchChannel(2, false)]),
                _ => new OutletDevice(id, $"outlet-{i}", $"Outlet {i}", true, now, [new OutletChannel(1, true)], new PowerSpec(Power: 12.5)),
            };
            await factory.CreateTypedDeviceAsync(id, canonical.Type.ToString(), "{}", "{\"state\":\"ON\"}", canonicalDevice: canonical);
            await AddDeviceCapabilityRowsAsync(id, canonical.Type);
            seeded.Add(new SeededDevice(id, raw is not null));
        }

        return seeded;
    }

    private async Task AddDeviceCapabilityRowsAsync(Guid deviceId, DeviceType type)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        foreach (var entry in CanonicalCapabilityCatalog.All[type])
        {
            var allowed = entry.AllowedTokens is { Count: > 0 } tokens ? JsonSerializer.Serialize(tokens) : null;
            dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, entry.Key, entry.Label, true, entry.Unit, allowed));
        }

        await dbContext.SaveChangesAsync();
    }
}
