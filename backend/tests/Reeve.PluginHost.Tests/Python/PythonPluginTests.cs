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
        (await HomeAsync(archive.RuntimeIn(directory.Combine("python")))).Should().BeNull();
        archive.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("3.14", "3.14")]
    [InlineData(">=3.14", "3.14")]
    [InlineData(">=3.9", "3.14")]
    [InlineData(">=3.14", "3.15")]
    public async Task A_plugin_gets_a_python_that_fits_its_need(string needed, string offered)
    {
        await NeedAsync($$"""{"python":"{{needed}}"}""");
        var python = archive.RuntimeIn(directory.Combine("python"), offered);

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

        var refused = await RefusalAsync(offered is null ? null : archive.RuntimeIn(directory.Combine("python"), offered));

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

        (await RefusalAsync(archive.RuntimeIn(directory.Combine("python")))).Message.Should().Contain(PythonPluginFile.FileName);
    }

    [Fact]
    public async Task A_failed_installation_is_the_reason_the_plugin_gives()
    {
        await NeedAsync("""{"python":"3.14"}""");
        archive.Offline = true;

        (await RefusalAsync(archive.RuntimeIn(directory.Combine("python")), PoolCallCodes.HandlerFailed)).Message.Should().Contain("no route to the host");
    }

    [Fact]
    public async Task A_plugin_whose_python_is_still_being_installed_says_so_and_starts_when_it_is_there()
    {
        await NeedAsync("""{"python":"3.14"}""");
        archive.HeldArchive = new PythonTestArchive.Held();
        var clock = new ObservedTimeProvider();
        var python = archive.RuntimeIn(directory.Combine("python"), clock: clock);
        var refusal = RefusalAsync(python, PoolCallCodes.HandlerFailed);
        await archive.HeldArchive.WaitAsync();
        await clock.WhenTimerCreated(PythonRuntime.PluginPatience);

        clock.Advance(PythonRuntime.PluginPatience);
        (await refusal).Message.Should().Contain("still installing Python 3.14");
        archive.HeldArchive.Released.SetResult();

        (await HomeAsync(python)).Should().NotBeNull();
        archive.Downloads.Should().ContainSingle();
    }

    private async Task<PoolCallException> RefusalAsync(PythonRuntime? python, string code = PluginCallCodes.AssemblyNotLoadable)
    {
        var refused = (await this.Awaiting(test => test.HomeAsync(python)).Should().ThrowAsync<PoolCallException>()).Which;
        refused.Code.Should().Be(code);
        return refused;
    }

    private Task<string?> HomeAsync(PythonRuntime? python) =>
        PythonPluginFile.HomeForAsync(build, python, TestContext.Current.CancellationToken);

    private Task NeedAsync(string text) => File.WriteAllTextAsync(Path.Combine(build, PythonPluginFile.FileName), text);
}
