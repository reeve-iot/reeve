using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperExpressionSchemaProviderTests : IDisposable
{
    private readonly ReeveDbContext _db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    public void Dispose() => _db.Dispose();

    private void Seed(HelperType type, string name) =>
        _db.Helpers.Add(new Helper(Guid.NewGuid(), type, name, name, "null", "{}", null, Guid.NewGuid(), DateTimeOffset.UnixEpoch));

    private async Task<Dictionary<string, string>> HelperLeaves()
    {
        await _db.SaveChangesAsync();
        var provider = new HelperExpressionSchemaProvider(_db, AllDevicesVisible.Create());
        var roots = await provider.GetHelperSchemaAsync(Guid.NewGuid(), CancellationToken.None);
        var helper = roots.Single(r => r.Name == "helper");
        return (helper.Children ?? []).ToDictionary(c => c.Name, c => c.Type);
    }

    [Fact]
    public async Task Value_helpers_are_offered_with_their_terms_and_an_expression_derived_one_is_not()
    {
        Seed(HelperType.Boolean, "flag");
        Seed(HelperType.Number, "level");
        Seed(HelperType.Counter, "count");
        Seed(HelperType.DateTime, "since");
        Seed(HelperType.ExpressionDerived, "derived");

        (await HelperLeaves()).Should().Equal(new Dictionary<string, string>
        {
            ["count"] = "Int", ["flag"] = "Boolean", ["level"] = "Number", ["since"] = "Int",
        });
    }

    [Fact]
    public async Task A_name_two_unattached_helpers_share_is_not_offered()
    {
        Seed(HelperType.Boolean, "twin");
        Seed(HelperType.Number, "twin");
        Seed(HelperType.Boolean, "single");

        (await HelperLeaves()).Keys.Should().Equal("single");
    }

    [Fact]
    public async Task An_expression_derived_helper_is_offered_with_its_declared_result_type_only_when_it_has_one()
    {
        _db.Helpers.Add(new Helper(Guid.NewGuid(), HelperType.ExpressionDerived, "typed", "typed", "null", "{}", null, Guid.NewGuid(),
            DateTimeOffset.UnixEpoch, resultType: "Collection<String>?"));
        Seed(HelperType.ExpressionDerived, "untyped");

        (await HelperLeaves()).Should().Equal(new Dictionary<string, string> { ["typed"] = "Collection<String>?" });
    }

    private static string[] Flatten(ExpressionContextSchemaNode node, string prefix = "") =>
        node.Children is null or { Count: 0 }
            ? [$"{prefix}{node.Name}:{node.Type}"]
            : [.. node.Children.SelectMany(child => Flatten(child, $"{prefix}{node.Name}."))];

    [Fact]
    public async Task Devices_are_offered_with_the_keys_they_declare_and_the_term_of_each_and_their_raw_payload_as_Json()
    {
        var source = new DeviceSource(Guid.NewGuid(), "ext-lamp", "Light", "1.0", DateTimeOffset.UnixEpoch);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "On"),
            new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "Brightness"),
            new CapabilityAvailability("light.color", CapabilityKind.Color, true, "Color"),
            new CapabilityAvailability("light.effect", CapabilityKind.OpenEnum, true, "Effect"),
        ]);
        var state = new DeviceCurrentState(source.Id, JsonDocument.Parse("""{"temp":1}"""), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            null, JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options));
        typeof(DeviceSource).GetProperty(nameof(DeviceSource.CurrentState))!.SetValue(source, state);
        _db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();

        var provider = new HelperExpressionSchemaProvider(_db, AllDevicesVisible.Create());
        var roots = await provider.GetHelperSchemaAsync(Guid.NewGuid(), CancellationToken.None);

        Flatten(roots.Single(r => r.Name == "device")).Should().BeEquivalentTo(
            "device.Lamp.light.isOn:Boolean", "device.Lamp.light.brightness:Number", "device.Lamp.light.effect:String");
        Flatten(roots.Single(r => r.Name == "deviceRaw")).Should().BeEquivalentTo("deviceRaw.Lamp:Json?");
    }

    private LogicalDevice AddDevice(string name, params (string Key, CapabilityKind Kind)[] declared)
    {
        var source = new DeviceSource(Guid.NewGuid(), "ext-" + Guid.NewGuid().ToString("N"), "Light", "1.0", DateTimeOffset.UnixEpoch);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [.. declared.Select(d => new CapabilityAvailability(d.Key, d.Kind, true, d.Key))]);
        var state = new DeviceCurrentState(source.Id, JsonDocument.Parse("{}"), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            null, JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options));
        typeof(DeviceSource).GetProperty(nameof(DeviceSource.CurrentState))!.SetValue(source, state);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", name, null, source, DateTimeOffset.UnixEpoch);
        _db.LogicalDevices.Add(device);
        return device;
    }

    [Fact]
    public async Task A_three_segment_catalogue_key_is_not_offered_because_the_check_refuses_it()
    {
        AddDevice("Plug", ("outlet.backlight", CapabilityKind.Toggle), ("outlet.power.power", CapabilityKind.Number));
        await _db.SaveChangesAsync();

        var roots = await new HelperExpressionSchemaProvider(_db, AllDevicesVisible.Create())
            .GetHelperSchemaAsync(Guid.NewGuid(), CancellationToken.None);

        Flatten(roots.Single(r => r.Name == "device")).Should().Equal("device.Plug.outlet.backlight:Boolean");
    }

    [Fact]
    public async Task A_name_is_unique_over_every_live_device_so_one_the_caller_cannot_see_still_hides_it()
    {
        AddDevice("Porch", ("light.isOn", CapabilityKind.Toggle));
        var hidden = AddDevice("Porch", ("light.isOn", CapabilityKind.Toggle));
        AddDevice("Hall", ("light.isOn", CapabilityKind.Toggle));
        await _db.SaveChangesAsync();

        var roots = await new HelperExpressionSchemaProvider(_db, AllDevicesVisible.Create(hidden.Id))
            .GetHelperSchemaAsync(Guid.NewGuid(), CancellationToken.None);

        Flatten(roots.Single(r => r.Name == "device")).Should().Equal("device.Hall.light.isOn:Boolean");
        Flatten(roots.Single(r => r.Name == "deviceRaw")).Should().Equal("deviceRaw.Hall:Json?");
    }

    [Theory]
    [InlineData("Sensor-1")]
    [InlineData("Lamp (detached)")]
    [InlineData("Hall/Door")]
    [InlineData("Plug 2.5")]
    public async Task A_device_name_that_saving_refuses_is_not_offered(string name)
    {
        AddDevice(name, ("light.isOn", CapabilityKind.Toggle));
        AddDevice("Living Room Lamp", ("light.isOn", CapabilityKind.Toggle));
        await _db.SaveChangesAsync();

        var roots = await new HelperExpressionSchemaProvider(_db, AllDevicesVisible.Create())
            .GetHelperSchemaAsync(Guid.NewGuid(), CancellationToken.None);

        Flatten(roots.Single(r => r.Name == "device")).Should().Equal("device.Living Room Lamp.light.isOn:Boolean");
        Flatten(roots.Single(r => r.Name == "deviceRaw")).Should().Equal("deviceRaw.Living Room Lamp:Json?");
    }

    private class AllDevicesVisible : DispatchProxy
    {
        public static IAuthorizationService Create() => Create<IAuthorizationService, AllDevicesVisible>();

        public static IAuthorizationService Create(Guid hiddenDeviceId)
        {
            var proxy = Create<IAuthorizationService, AllDevicesVisible>();
            ((AllDevicesVisible)(object)proxy).hidden = hiddenDeviceId;
            return proxy;
        }

        private Guid hidden;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IAuthorizationService.GetAccessibleDevicesFilterAsync)
                ? Task.FromResult<Expression<Func<LogicalDevice, bool>>>(device => device.Id != hidden)
                : throw new NotSupportedException(targetMethod?.Name);
    }
}
