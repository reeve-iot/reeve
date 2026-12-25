using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Python;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Python;

public sealed class PythonFitTests
{
    private const string From313 = """{"minimum":"3.13"}""";
    private const string From315 = """{"minimum":"3.15"}""";
    private const string From316 = """{"minimum":"3.16"}""";
    private const string Only314 = """{"versions":["3.14"]}""";
    private const string Only312And315 = """{"versions":["3.12","3.15"]}""";

    [Theory]
    [InlineData("3.12", From313, false)]
    [InlineData("3.13", From313, true)]
    [InlineData("3.15", From313, true)]
    [InlineData("3.14", Only314, true)]
    [InlineData("3.15", Only314, false)]
    [InlineData("3.12", Only312And315, true)]
    [InlineData("3.14", Only312And315, false)]
    [InlineData("recommended", From313, true)]
    [InlineData("recommended", From315, false)]
    [InlineData("recommended", Only314, true)]
    [InlineData("recommended", Only312And315, false)]
    [InlineData("latest", From313, true)]
    [InlineData("latest", From316, true)]
    [InlineData("latest", Only314, false)]
    [InlineData("latest", Only312And315, false)]
    [InlineData("none", From313, false)]
    [InlineData("none", Only314, false)]
    [InlineData(null, From313, false)]
    public void The_setting_of_a_pool_fits_a_plugin_or_not(string? setting, string needed, bool fits) =>
        (PythonFit.RefusalBySetting(Plugin(needed), "main", PythonChoice.Find(setting)) is null).Should().Be(fits);

    [Theory]
    [InlineData("3.12.16", From313, false)]
    [InlineData("3.13.0", From313, true)]
    [InlineData("3.15.3", From313, true)]
    [InlineData("3.15.3", From316, false)]
    [InlineData("3.14.11", Only314, true)]
    [InlineData("3.15.3", Only314, false)]
    [InlineData("3.12.16", Only312And315, true)]
    [InlineData("3.14.11", Only312And315, false)]
    public void An_installed_version_fits_a_plugin_or_not(string installed, string needed, bool fits) =>
        (PythonFit.RefusalByVersion(Plugin(needed), "main", Version.Parse(installed)) is null).Should().Be(fits);

    [Theory]
    [InlineData("none", """{"versions":["3.14","3.15"]}""", "runs on Python 3.14 and 3.15. The pool 'main' has no Python. Choose Python 3.14 or 3.15 in the settings of the pool, or run the plugin in a pool that has it.")]
    [InlineData("latest", """{"versions":["3.13","3.14","3.15"]}""", "runs on Python 3.13, 3.14 and 3.15. The pool 'main' has the latest Python and moves to each new Python by itself. Choose Python 3.13, 3.14 or 3.15 in the settings of the pool, or run the plugin in a pool that has it.")]
    [InlineData("3.13", Only314, "runs on Python 3.14. The pool 'main' has Python 3.13. Choose Python 3.14 in the settings of the pool, or run the plugin in a pool that has it.")]
    [InlineData("recommended", From315, "runs on Python 3.15 or later. The pool 'main' has Python 3.14. Choose Python 3.15 or later in the settings of the pool, or run the plugin in a pool that has it.")]
    public void A_refusal_says_what_the_plugin_needs_what_the_pool_has_and_what_to_do(string setting, string needed, string said) =>
        PythonFit.RefusalBySetting(Plugin(needed), "main", PythonChoice.Find(setting)).Should().Be("The plugin 'wled' 1.0.0 " + said);

    private static PythonPlugin Plugin(string needed)
    {
        using var root = JsonDocument.Parse($$"""{"python":{{needed}}}""");
        return new PythonPlugin("wled", "1.0.0", PythonRequirement.Read(root.RootElement)!);
    }
}
