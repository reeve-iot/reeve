using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDeviceTypeFailClosedTests
{
    private const string Garbage = "not-a-device-type";

    private static PluginManifestPermissions Requesting(params string[] deviceTypes) =>
        new([PluginPermissions.DevicesRead], [], deviceTypes, []);

    [Fact]
    public void A_stored_list_that_names_no_known_type_of_an_all_types_plugin_admits_no_type()
    {
        var grant = PluginEffectiveGrant.Resolve(Guid.NewGuid(), Requesting(), ([PluginPermissions.DevicesRead], [Garbage], []));

        grant.DeviceTypes.IsAllTypes.Should().BeFalse();
        grant.DeviceTypes.Admits("lock").Should().BeFalse();
    }

    [Fact]
    public void A_stored_list_of_a_specific_request_that_names_no_known_type_admits_no_type()
    {
        var grant = PluginEffectiveGrant.Resolve(Guid.NewGuid(), Requesting("Lock"), ([PluginPermissions.DevicesRead], [Garbage], []));

        grant.DeviceTypes.IsAllTypes.Should().BeFalse();
        grant.DeviceTypes.Admits("lock").Should().BeFalse();
    }

    [Fact]
    public void A_request_that_names_no_known_type_is_not_all_types_whatever_is_stored()
    {
        var empty = PluginEffectiveGrant.Resolve(Guid.NewGuid(), Requesting(Garbage), ([PluginPermissions.DevicesRead], [], []));
        var bundled = PluginEffectiveGrant.AtRequested(Requesting(Garbage));

        empty.DeviceTypes.IsAllTypes.Should().BeFalse();
        bundled.DeviceTypes.IsAllTypes.Should().BeFalse();
        bundled.DeviceTypes.Admits("lock").Should().BeFalse();
    }

    [Fact]
    public void An_empty_stored_list_of_an_all_types_plugin_and_a_valid_list_keep_their_meaning()
    {
        var all = PluginEffectiveGrant.Resolve(Guid.NewGuid(), Requesting(), ([PluginPermissions.DevicesRead], [], []));
        var some = PluginEffectiveGrant.Resolve(Guid.NewGuid(), Requesting(), ([PluginPermissions.DevicesRead], ["Lock", Garbage], []));
        var atRequested = PluginEffectiveGrant.AtRequested(Requesting("Lock"));

        all.DeviceTypes.IsAllTypes.Should().BeTrue();
        some.DeviceTypes.Admits("lock").Should().BeTrue();
        some.DeviceTypes.Admits("light").Should().BeFalse();
        atRequested.DeviceTypes.Admits("lock").Should().BeTrue();
        PluginEffectiveGrant.AtRequested(Requesting()).DeviceTypes.IsAllTypes.Should().BeTrue();
    }

    [Fact]
    public void A_grant_that_names_a_device_type_the_system_does_not_know_is_refused()
    {
        var grant = () => PluginGrantValidation.Validate(Requesting(), [PluginPermissions.DevicesRead], [Garbage], [], null);

        grant.Should().Throw<ArgumentException>().WithMessage($"*{Garbage}*");
    }

    [Fact]
    public void A_grant_of_known_device_types_and_an_empty_one_are_accepted()
    {
        PluginGrantValidation.Validate(Requesting(), [PluginPermissions.DevicesRead], ["lock"], [], null).DeviceTypes.Should().Equal("Lock");
        PluginGrantValidation.Validate(Requesting(), [PluginPermissions.DevicesRead], [], [], null).DeviceTypes.Should().BeEmpty();
    }
}
