using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Python;
using Reeve.PluginHost.Tests.Files;
using Xunit;

namespace Reeve.PluginHost.Tests.Python;

public sealed class PythonPluginTests : IDisposable
{
    private readonly FilesTestDirectory directory = new();
    private readonly PythonTestArchive archive = new() { Published = ["3.12.16", "3.13.18", "3.14.11", "3.15.3"] };
    private readonly string build;

    public PythonPluginTests()
    {
        build = Directory.CreateDirectory(Path.Combine(directory.Root, "build")).FullName;
    }

    public void Dispose() => directory.Dispose();

    [Fact]
    public async Task A_plugin_that_needs_no_python_gets_none()
    {
        (await HomeAsync(archive.RuntimeIn(directory.Root))).Should().BeNull();
        archive.Downloads.Should().BeEmpty();
    }

    [Theory]
    [InlineData("3.14", "3.14")]
    [InlineData(">=3.14", "3.14")]
    [InlineData(">=3.9", "3.14")]
    [InlineData(">=3.14", "3.15")]
    public async Task A_plugin_gets_a_python_that_fits_its_need(string needed, string offered)
    {
        await NeedAsync($$"""{"python":"{{needed}}"}""");
        var python = archive.RuntimeIn(directory.Root, offered);

        (await HomeAsync(python)).Should().Be((await python.InstallationAsync()).Home);
    }

    [Theory]
    [InlineData("3.14", null, "Python 3.14")]
    [InlineData("3.14", "3.13", "Python 3.14")]
    [InlineData("3.14", "3.15", "Python 3.14")]
    [InlineData(">=3.14", null, "Python 3.14 or later")]
    [InlineData(">=3.14", "3.12", "Python 3.14 or later")]
    public async Task A_pool_without_a_fitting_python_refuses_and_names_the_need(string needed, string? offered, string named)
    {
        await NeedAsync($$"""{"python":"{{needed}}"}""");

        var refused = await RefusalAsync(offered is null ? null : archive.RuntimeIn(directory.Root, offered));

        refused.Message.Should().Contain(named);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"python":""}""")]
    [InlineData("3.14")]
    [InlineData("no json")]
    [InlineData("""{"python":"3"}""")]
    [InlineData("""{"python":"3.14.2"}""")]
    [InlineData("""{"python":"<3.14"}""")]
    [InlineData("""{"python":"latest"}""")]
    public async Task A_file_that_names_no_version_is_refused(string text)
    {
        await NeedAsync(text);

        (await RefusalAsync(archive.RuntimeIn(directory.Root))).Message.Should().Contain(PythonPluginFile.FileName);
    }

    [Fact]
    public async Task A_failed_installation_is_the_reason_the_plugin_gives()
    {
        await NeedAsync("""{"python":"3.14"}""");
        archive.Offline = true;

        (await RefusalAsync(archive.RuntimeIn(directory.Root))).Message.Should().Contain("no route to the host");
    }

    private async Task<PoolCallException> RefusalAsync(PythonRuntime? python)
    {
        var refused = (await this.Awaiting(test => test.HomeAsync(python)).Should().ThrowAsync<PoolCallException>()).Which;
        refused.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        return refused;
    }

    private Task<string?> HomeAsync(PythonRuntime? python) =>
        PythonPluginFile.HomeForAsync(build, python, TestContext.Current.CancellationToken);

    private Task NeedAsync(string text) => File.WriteAllTextAsync(Path.Combine(build, PythonPluginFile.FileName), text);
}
