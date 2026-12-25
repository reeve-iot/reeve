using AwesomeAssertions;
using Reeve.PluginHost.Python;
using Xunit;

namespace Reeve.PluginHost.Tests.Python;

public sealed class PythonSettingsTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("none", null)]
    [InlineData("3.14", "3.14")]
    [InlineData("latest", "latest")]
    public void The_pool_has_the_python_it_is_told_to_have(string? value, string? choice) =>
        Read(value, null).Settings!.Choice?.Name.Should().Be(choice);

    [Fact]
    public void A_version_the_pool_cannot_install_is_refused_by_the_name_of_the_variable() =>
        Read("2.7", null).Error.Should().Contain(PythonRuntime.ChoiceVariable).And.Contain("3.14");

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("http://mirror.test/python", "http://mirror.test/python")]
    [InlineData("https://mirror.test:8443/python/", "https://mirror.test:8443/python/")]
    public void An_address_of_a_mirror_is_optional(string? value, string? address) =>
        Read("3.14", value).Settings!.Source.Mirror?.AbsoluteUri.Should().Be(address);

    [Theory]
    [InlineData("ftp://mirror.test/python")]
    [InlineData("file:///srv/python")]
    [InlineData("/srv/python")]
    [InlineData("mirror.test/python")]
    [InlineData("https://user:secret@mirror.test/python")]
    [InlineData("https://mirror.test/python?key=secret")]
    [InlineData("https://mirror.test/python#secret")]
    public void An_address_the_pool_cannot_read_from_is_refused_by_the_name_of_the_variable(string value) =>
        Read("3.14", value).Error.Should().Contain(PythonRuntime.SourceVariable).And.NotContain("secret");

    private static (PythonSettings? Settings, string? Error) Read(string? choice, string? source)
    {
        PythonSettings.TryRead(name => name == PythonRuntime.ChoiceVariable ? choice : source, "garage", "/var/lib/reeve", out var settings, out var error);
        return (settings, error);
    }
}
