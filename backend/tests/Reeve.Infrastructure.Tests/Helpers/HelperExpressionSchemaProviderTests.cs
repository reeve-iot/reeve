using System.Linq.Expressions;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperExpressionSchemaProviderTests : IDisposable
{
    private readonly DbContextOptions<ReeveDbContext> _options = new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;

    private readonly ReeveDbContext _db;

    public HelperExpressionSchemaProviderTests() => _db = new ReeveDbContext(_options);

    public void Dispose() => _db.Dispose();

    private HelperExpressionSchemaProvider NewProvider(IAuthorizationService authorization, ClaimsPrincipal? principal = null)
    {
        var currentUser = Substitute.For<ICurrentUserAccessor>();
        currentUser.Principal.Returns(principal);
        var stored = new ServiceCollection().AddScoped(_ => new ReeveDbContext(_options)).BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        return new HelperExpressionSchemaProvider(
            _db, authorization, currentUser, HelperContexts.Devices(stored), HelperContexts.Helpers(stored));
    }

    private void Seed(HelperType type, string name) =>
        _db.Helpers.Add(new Helper(Guid.NewGuid(), type, name, name, "null", "{}", null, Guid.NewGuid(), DateTimeOffset.UnixEpoch));

    private async Task<Dictionary<string, string>> HelperLeaves()
    {
        await _db.SaveChangesAsync();
        var provider = NewProvider(AllDevicesVisible.Create());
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
    public async Task Helpers_that_share_a_name_are_each_offered_under_their_id()
    {
        Seed(HelperType.Boolean, "twin");
        Seed(HelperType.Number, "twin");
        Seed(HelperType.Boolean, "single");
        var twins = _db.Helpers.Local.Where(h => h.Name == "twin").Select(h => h.Id.ToString("N")).ToList();

        (await HelperLeaves()).Keys.Should().BeEquivalentTo(["single", .. twins]);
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

        var provider = NewProvider(AllDevicesVisible.Create());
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

        var roots = await NewProvider(AllDevicesVisible.Create())
            .GetHelperSchemaAsync(Guid.NewGuid(), CancellationToken.None);

        Flatten(roots.Single(r => r.Name == "device")).Should().Equal("device.Plug.outlet.backlight:Boolean");
    }

    private async Task<IReadOnlyList<ExpressionContextSchemaNode>> Offered(string root, Guid? hidden = null)
    {
        await _db.SaveChangesAsync();
        var authorization = hidden is { } id ? AllDevicesVisible.Create(id) : AllDevicesVisible.Create();
        var roots = await NewProvider(authorization)
            .GetHelperSchemaAsync(Guid.NewGuid(), CancellationToken.None);
        return roots.Single(r => r.Name == root).Children ?? [];
    }

    [Fact]
    public async Task A_name_a_hidden_device_shares_is_written_as_the_id_and_the_hidden_device_is_not_offered()
    {
        var porch = AddDevice("Porch", ("light.isOn", CapabilityKind.Toggle));
        var hidden = AddDevice("Porch", ("light.isOn", CapabilityKind.Toggle));
        var hall = AddDevice("Hall", ("light.isOn", CapabilityKind.Toggle));

        var devices = await Offered("device", hidden.Id);

        devices.Select(d => (d.Name, d.Label, d.Reference)).Should().Equal(
            ("Hall", "Hall", hall.Id.ToString("N")),
            (porch.Id.ToString("N"), "Porch", porch.Id.ToString("N")));
    }

    [Fact]
    public async Task Two_devices_of_one_name_are_told_apart_by_their_rooms()
    {
        var kitchen = new Room(Guid.NewGuid(), Guid.NewGuid(), "Kitchen", 0, null, DateTimeOffset.UnixEpoch);
        _db.Rooms.Add(kitchen);
        var first = AddDevice("Lamp", ("light.isOn", CapabilityKind.Toggle));
        var second = AddDevice("Lamp", ("light.isOn", CapabilityKind.Toggle));
        _db.Entry(first).Property(d => d.RoomId).CurrentValue = kitchen.Id;

        var devices = await Offered("deviceRaw");

        devices.Select(d => (d.Label, d.Reference)).Should().Equal(
            ("Lamp (Kitchen)", first.Id.ToString("N")),
            ("Lamp (no room)", second.Id.ToString("N")));
    }

    [Theory]
    [InlineData("Sensor-1")]
    [InlineData("Lamp (detached)")]
    [InlineData("Hall/Door")]
    [InlineData("Plug 2.5")]
    public async Task A_device_name_that_saving_refuses_is_offered_under_the_id(string name)
    {
        var device = AddDevice(name, ("light.isOn", CapabilityKind.Toggle));

        var offered = (await Offered("device")).Single();

        offered.Name.Should().Be(device.Id.ToString("N"));
        offered.Label.Should().Be(name);
    }

    [Fact]
    public async Task A_helper_of_a_device_is_offered_by_id_and_only_while_the_device_is_visible()
    {
        var lamp = AddDevice("Lamp", ("light.isOn", CapabilityKind.Toggle));
        var secret = AddDevice("Safe", ("light.isOn", CapabilityKind.Toggle));
        var armed = new Helper(Guid.NewGuid(), HelperType.Boolean, "armed", "Armed", "null", "{}", lamp.Id, Guid.NewGuid(),
            DateTimeOffset.UnixEpoch);
        _db.Helpers.Add(armed);
        _db.Helpers.Add(new Helper(Guid.NewGuid(), HelperType.Boolean, "code", "Code", "null", "{}", secret.Id, Guid.NewGuid(),
            DateTimeOffset.UnixEpoch));

        var helpers = await Offered("helper", secret.Id);

        helpers.Select(h => (h.Name, h.Label, h.Reference)).Should().Equal(
            (armed.Id.ToString("N"), "Lamp → armed", armed.Id.ToString("N")));
    }

    [Fact]
    public async Task A_scoped_token_is_offered_only_the_devices_and_helpers_of_devices_in_its_scope()
    {
        var lamp = AddDevice("Lamp", ("light.isOn", CapabilityKind.Toggle));
        var safe = AddDevice("Safe", ("light.isOn", CapabilityKind.Toggle));
        _db.Helpers.Add(new Helper(Guid.NewGuid(), HelperType.Boolean, "armed", "Armed", "null", "{}", lamp.Id, Guid.NewGuid(),
            DateTimeOffset.UnixEpoch));
        _db.Helpers.Add(new Helper(Guid.NewGuid(), HelperType.Boolean, "code", "Code", "null", "{}", safe.Id, Guid.NewGuid(),
            DateTimeOffset.UnixEpoch));
        await _db.SaveChangesAsync();
        var token = new ClaimsPrincipal(new ClaimsIdentity("token"));

        var roots = await NewProvider(AllDevicesVisible.Scoped(token, lamp.Id), token)
            .GetHelperSchemaAsync(Guid.NewGuid(), CancellationToken.None);

        string[] Labels(string root) => [.. (roots.Single(r => r.Name == root).Children ?? []).Select(c => c.Label!)];
        Labels("device").Should().Equal("Lamp");
        Labels("deviceRaw").Should().Equal("Lamp");
        Labels("helper").Should().Equal("Lamp → armed");
    }

    [Fact]
    public async Task Two_devices_of_one_name_without_a_room_still_get_different_labels()
    {
        var first = AddDevice("Lamp", ("light.isOn", CapabilityKind.Toggle));
        var second = AddDevice("Lamp", ("light.isOn", CapabilityKind.Toggle));

        var devices = await Offered("device");

        devices.Select(d => d.Label).Should().BeEquivalentTo(
            $"Lamp (no room) #{first.Id.ToString("N")[..4]}",
            $"Lamp (no room) #{second.Id.ToString("N")[..4]}");
        devices.Select(d => d.Label).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task A_standalone_helper_is_offered_by_its_name_with_its_id_beside_it()
    {
        var helper = new Helper(Guid.NewGuid(), HelperType.Boolean, "vacation_mode", "Vacation", "null", "{}", null,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        _db.Helpers.Add(helper);

        var offered = (await Offered("helper")).Single();

        (offered.Name, offered.Label, offered.Reference).Should().Be(
            ("vacation_mode", "vacation_mode", helper.Id.ToString("N")));
    }

    [Fact]
    public async Task The_room_is_carried_by_a_device_and_by_its_helpers_even_when_the_name_is_unique()
    {
        var kitchen = new Room(Guid.NewGuid(), Guid.NewGuid(), "Kitchen", 0, null, DateTimeOffset.UnixEpoch);
        _db.Rooms.Add(kitchen);
        var lamp = AddDevice("Lamp", ("light.isOn", CapabilityKind.Toggle));
        _db.Entry(lamp).Property(d => d.RoomId).CurrentValue = kitchen.Id;
        _db.Helpers.Add(new Helper(Guid.NewGuid(), HelperType.Boolean, "armed", "Armed", "null", "{}", lamp.Id, Guid.NewGuid(),
            DateTimeOffset.UnixEpoch));

        (await Offered("device")).Single().Description.Should().Be("Kitchen");
        (await Offered("helper")).Single().Description.Should().Be("Armed — Kitchen");
    }

    [Fact]
    public async Task The_helpers_offered_to_a_workflow_are_those_of_the_helper_scope()
    {
        var kitchen = new Room(Guid.NewGuid(), Guid.NewGuid(), "Kitchen", 0, null, DateTimeOffset.UnixEpoch);
        _db.Rooms.Add(kitchen);
        var lamp = AddDevice("Lamp", ("light.isOn", CapabilityKind.Toggle));
        var namesake = AddDevice("Lamp", ("light.isOn", CapabilityKind.Toggle));
        var secret = AddDevice("Safe", ("light.isOn", CapabilityKind.Toggle));
        _db.Entry(lamp).Property(d => d.RoomId).CurrentValue = kitchen.Id;
        foreach (var (name, owner) in new (string, Guid?)[]
                 {
                     ("armed", lamp.Id), ("armed", namesake.Id), ("code", secret.Id), ("vacation", null),
                 })
        {
            _db.Helpers.Add(new Helper(Guid.NewGuid(), HelperType.Boolean, name, name, "null", "{}", owner, Guid.NewGuid(),
                DateTimeOffset.UnixEpoch));
        }

        await _db.SaveChangesAsync();
        var provider = NewProvider(AllDevicesVisible.Create(secret.Id));

        var ofWorkflow = await provider.GetWorkflowHelperSchemaAsync(Guid.NewGuid(), CancellationToken.None);

        var ofHelper = (await provider.GetHelperSchemaAsync(Guid.NewGuid(), CancellationToken.None))
            .Single(root => root.Name == "helper");
        ofWorkflow.Children.Should().Equal(ofHelper.Children);
        ofWorkflow.Children!.Select(helper => helper.Label).Should().Equal(
            ofWorkflow.Children!.Select(helper => helper.Label).Distinct());
        ofWorkflow.Children.Should().HaveCount(3);
        ofWorkflow.Description.Should().BeNull();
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

        public static IAuthorizationService Scoped(ClaimsPrincipal token, Guid allowedDeviceId)
        {
            var proxy = Create<IAuthorizationService, AllDevicesVisible>();
            ((AllDevicesVisible)(object)proxy).scope = (token, allowedDeviceId);
            return proxy;
        }

        private Guid hidden;
        private (ClaimsPrincipal Token, Guid AllowedDeviceId)? scope;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name switch
            {
                nameof(IAuthorizationService.GetAccessibleDevicesFilterAsync) =>
                    Task.FromResult<Expression<Func<LogicalDevice, bool>>>(device => device.Id != hidden),
                nameof(IAuthorizationService.FilterDevicesWithinPatScopeAsync) =>
                    Task.FromResult<IReadOnlySet<Guid>>(Within((ClaimsPrincipal)args![0]!, (IReadOnlyCollection<Guid>)args[1]!)),
                _ => throw new NotSupportedException(targetMethod?.Name),
            };

        private HashSet<Guid> Within(ClaimsPrincipal principal, IReadOnlyCollection<Guid> deviceIds) =>
            [.. deviceIds.Where(id => scope is not { } limit || limit.Token != principal || limit.AllowedDeviceId == id)];
    }
}
