using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginPackaging.Hosts;
using Xunit;

namespace Reeve.PluginPackaging.Tests.Hosts;

public sealed class PluginConfigHostTokenTests
{
    private static readonly PluginConfigField[] Schema =
    [
        new("OnvifHost", "ONVIF address", PluginConfigFieldType.Text, false, false, null, null),
        new("BrokerUrl", "Broker URL", PluginConfigFieldType.Password, false, true, null, null),
        new("OnvifPort", "ONVIF port", PluginConfigFieldType.Integer, false, false, null, null),
        new("Notes", "Notes", PluginConfigFieldType.LargeText, false, false, null, null),
    ];

    [Theory]
    [InlineData("")]
    [InlineData("Onvif Host")]
    [InlineData("Onvif:Host")]
    public void The_sdk_helper_refuses_a_field_name_no_token_can_carry(string key)
    {
        var build = () => PluginHostTokens.FromConfig(key, PluginConfigHostMode.Host);

        build.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("key");
    }

    [Theory]
    [InlineData(PluginConfigHostMode.Host, false)]
    [InlineData((PluginConfigHostMode)2, true)]
    [InlineData((PluginConfigHostMode)99, true)]
    public void The_sdk_helper_refuses_a_mode_it_does_not_define(PluginConfigHostMode mode, bool refused)
    {
        var build = () => PluginHostTokens.FromConfig("OnvifHost", mode);

        if (refused) build.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("mode");
        else build.Should().NotThrow();
    }

    private static PluginFactoryDescriptor Described(string[] hosts) =>
        new("Acme Camera", "Acme Camera", PluginCategory.Input, Schema, [], [PluginPermissions.HttpOutbound], [], hosts, false);

    [Theory]
    [InlineData("config:OnvifHost:host", PluginConfigHostTokenFault.None)]
    [InlineData("config:onvifhost:url", PluginConfigHostTokenFault.None)]
    [InlineData("config:Missing:host", PluginConfigHostTokenFault.UndeclaredField)]
    [InlineData("config:OnvifPort:host", PluginConfigHostTokenFault.UnsupportedFieldType)]
    [InlineData("config:Notes:url", PluginConfigHostTokenFault.UnsupportedFieldType)]
    public void A_described_factory_names_a_declared_text_or_password_field_in_its_config_host_tokens(string token, PluginConfigHostTokenFault expected)
    {
        PluginConfigHostTokenFault[] faults = expected == PluginConfigHostTokenFault.None ? [] : [expected];

        PluginConfigHostToken.DeclaredFaults(Described([token]), "acme.camera", null).Select(f => f.Code).Should().Equal(faults);
        PluginConfigHostToken.DeclaredFaults(Described(["api.example.com"]), "acme.camera", [token]).Select(f => f.Code).Should().Equal(faults);
    }

    [Fact]
    public void A_described_factory_that_reads_one_field_in_both_modes_is_refused()
    {
        PluginConfigHostToken.DeclaredFaults(Described(["config:OnvifHost:host"]), "acme.camera", ["config:onvifhost:url"])
            .Select(f => f.Code).Should().Equal(PluginConfigHostTokenFault.ConflictingModes);
    }

    [Fact]
    public void A_described_factory_with_two_fields_named_alike_cannot_back_a_token()
    {
        var twins = Described(["config:Twin:host"]) with
        {
            ConfigurationSchema =
            [
                new("Twin", "Twin", PluginConfigFieldType.Text, false, false, null, null),
                new("TWIN", "TWIN", PluginConfigFieldType.Text, false, false, null, null),
            ],
        };

        PluginConfigHostToken.DeclaredFaults(twins, "acme.camera", null).Select(f => f.Code)
            .Should().Equal(PluginConfigHostTokenFault.AmbiguousField);
    }

    [Fact]
    public void A_declaration_without_a_factory_backs_no_token()
    {
        var faults = PluginConfigHostToken.DeclaredFaults(null, "acme.camera", ["config:OnvifHost:host"]);

        faults.Should().ContainSingle().Which.Should().Be(PluginConfigHostFault.NoFactoryFor("acme.camera"));
    }
}
