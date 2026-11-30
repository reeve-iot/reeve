using AwesomeAssertions;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class WorkflowInputDeclarationsTests
{
    [Fact]
    public void Only_parameters_declared_as_property_terms_are_named_whatever_the_case_of_the_keys()
    {
        WorkflowInputDeclarations.PropertyParameters(
            """[{"name":"target","type":"Property<Boolean>"},{"Name":"other","Type":"Property<Collection<String>>?"},{"name":"level","type":"Property<Number>"},{"name":"lamp","type":"Device"},{"name":"old","type":"DeviceCapability"},{"name":"note","type":"String"}]""")
            .Should().BeEquivalentTo("target", "other", "level");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"name\":\"target\",\"type\":\"Property<Boolean>\"}")]
    [InlineData("[1,{\"type\":\"Property<Boolean>\"},{\"name\":\"\",\"type\":\"Property<Boolean>\"}]")]
    [InlineData("[{\"name\":\"target\",\"type\":\"Property\"},{\"name\":\"bad\",\"type\":\"Property<\"}]")]
    public void A_declaration_that_does_not_read_names_nothing(string? json)
    {
        WorkflowInputDeclarations.PropertyParameters(json).Should().BeEmpty();
    }

    [Fact]
    public void Channel_parameters_are_property_bindings_so_a_collapse_or_renumber_reads_them_as_such()
    {
        WorkflowInputDeclarations.PropertyParameters(
            """[{"name":"plug","type":"OutletChannel"},{"name":"gang","type":"SwitchChannel?"},{"name":"lamp","type":"LightDevice"},{"name":"many","type":"Collection<OutletChannel>"}]""")
            .Should().BeEquivalentTo("plug", "gang");
    }
}
