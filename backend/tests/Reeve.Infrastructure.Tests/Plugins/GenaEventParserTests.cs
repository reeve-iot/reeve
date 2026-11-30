using AwesomeAssertions;
using Reeve.PluginAbstractions.Upnp;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class GenaEventParserTests
{
    [Fact]
    public void Parses_direct_property_values()
    {
        const string xml =
            "<e:propertyset xmlns:e=\"urn:schemas-upnp-org:event-1-0\">" +
            "<e:property><Volume>25</Volume></e:property>" +
            "<e:property><Mute>0</Mute></e:property>" +
            "</e:propertyset>";

        var props = GenaEventParser.ParsePropertySet(xml);

        props.Should().HaveCount(2);
        props["Volume"].Should().Be("25");
        props["Mute"].Should().Be("0");
    }

    [Fact]
    public void Captures_LastChange_as_unescaped_nested_xml()
    {
        const string xml =
            "<e:propertyset xmlns:e=\"urn:schemas-upnp-org:event-1-0\">" +
            "<e:property><LastChange>&lt;Event&gt;&lt;InstanceID val=\"0\"&gt;&lt;TransportState val=\"PLAYING\"/&gt;&lt;/InstanceID&gt;&lt;/Event&gt;</LastChange></e:property>" +
            "</e:propertyset>";

        var props = GenaEventParser.ParsePropertySet(xml);

        props.Should().ContainKey("LastChange");
        props["LastChange"].Should().Contain("<TransportState val=\"PLAYING\"/>",
            "the LastChange value is the un-escaped nested event XML for the driver to parse further");
    }

    [Fact]
    public void Matches_by_local_name_regardless_of_namespace_prefix()
    {
        const string xml =
            "<propertyset xmlns=\"urn:schemas-upnp-org:event-1-0\">" +
            "<property><Volume>50</Volume></property>" +
            "</propertyset>";

        var props = GenaEventParser.ParsePropertySet(xml);

        props["Volume"].Should().Be("50");
    }

    [Fact]
    public void Malformed_or_empty_input_yields_empty_map_without_throwing()
    {
        GenaEventParser.ParsePropertySet("not xml at all <<<").Should().BeEmpty();
        GenaEventParser.ParsePropertySet("").Should().BeEmpty();
        GenaEventParser.ParsePropertySet("<e:propertyset xmlns:e=\"urn:schemas-upnp-org:event-1-0\"/>").Should().BeEmpty();
    }
}
