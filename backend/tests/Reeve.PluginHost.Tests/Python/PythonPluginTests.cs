using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Python;
using Reeve.PluginHost.Tests.Files;
using Reeve.PluginHost.Tests.NativePlugins;
using Xunit;

namespace Reeve.PluginHost.Tests.Python;

public sealed class PythonPluginTests : IDisposable
{
    private const string From314 = """{"minimum":"3.14"}""";
    private const string Only314 = """{"versions":["3.14"]}""";
    private const string Target = "plugin.python";

    private static readonly (string, string) Tells = (Target, "python");

    private readonly FilesTestDirectory directory = new();
    private readonly PythonTestArchive archive = new() { Published = ["3.12.16", "3.13.18", "3.14.11", "3.15.3"] };

    public void Dispose() => directory.Dispose();

    [Fact]
    public async Task A_plugin_that_needs_no_python_is_not_told_of_the_one_the_pool_has()
    {
        await using var rig = new NativeRig(python: Python("3.14"));

        (await HomeAsync(rig, rig.Offer(Tells))).Should().BeEmpty();
        archive.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Only314, "3.14")]
    [InlineData(From314, "3.14")]
    [InlineData(From314, "3.15")]
    [InlineData(From314, "latest")]
    public async Task A_plugin_starts_with_a_python_that_fits(string needed, string offered)
    {
        var python = Python(offered);
        await using var rig = new NativeRig(python: python);

        (await HomeAsync(rig, rig.OfferPython(needed, Tells))).Should().Be((await python.InstallationAsync()).Home);
    }

    [Theory]
    [InlineData(Only314, null, "has no Python")]
    [InlineData(Only314, "3.13", "has Python 3.13.18")]
    [InlineData(Only314, "3.15", "has Python 3.15.3")]
    [InlineData(From314, null, "has no Python")]
    [InlineData(From314, "3.12", "has Python 3.12.16")]
    public async Task A_plugin_is_refused_by_a_pool_without_a_fitting_python(string needed, string? offered, string has)
    {
        await using var rig = new NativeRig(python: offered is null ? null : Python(offered));

        var refused = await RefusalAsync(rig, rig.OfferPython(needed));

        refused.Code.Should().Be(PluginCallCodes.PythonUnfit);
        refused.Message.Should().Contain($"The pool '{NativeRig.PoolId}' {has}.");
    }

    [Theory]
    [InlineData("""{"minimum":"3"}""")]
    [InlineData("\"3.14\"")]
    public async Task A_build_whose_file_is_damaged_is_refused_as_a_build_that_cannot_be_loaded(string needed)
    {
        await using var rig = new NativeRig(python: Python("3.14"));

        (await RefusalAsync(rig, rig.OfferPython(needed))).Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
    }

    [Fact]
    public async Task A_failed_installation_is_the_reason_the_plugin_gives_and_the_next_start_tries_again()
    {
        archive.Offline = true;
        await using var rig = new NativeRig(python: Python("3.14"));
        var digest = rig.OfferPython(Only314, Tells);

        var refused = await RefusalAsync(rig, digest);
        archive.Offline = false;

        refused.Code.Should().Be(PluginCallCodes.PythonUnfit);
        refused.Message.Should().Contain("no route to the host");
        (await HomeAsync(rig, digest)).Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_plugin_whose_python_is_still_being_installed_says_so_and_starts_when_it_is_there()
    {
        archive.HeldArchive = new PythonTestArchive.Held();
        var clock = new ObservedTimeProvider();
        await using var rig = new NativeRig(python: Python("3.14", clock));
        var digest = rig.OfferPython(Only314, Tells);
        var refusal = RefusalAsync(rig, digest);
        await archive.HeldArchive.WaitAsync();
        await clock.WhenTimerCreated(PythonRuntime.PluginPatience);

        clock.Advance(PythonRuntime.PluginPatience);
        var refused = await refusal;
        archive.HeldArchive.Released.SetResult();

        refused.Code.Should().Be(PluginCallCodes.PythonUnfit);
        refused.Message.Should().Contain("still installing Python 3.14");
        (await HomeAsync(rig, digest)).Should().NotBeEmpty();
        archive.Downloads.Should().ContainSingle();
    }

    private PythonRuntime Python(string choice, TimeProvider? clock = null) => archive.RuntimeIn(directory.Combine("python"), choice, clock: clock);

    private static async Task<string?> HomeAsync(NativeRig rig, string digest)
    {
        using var plugin = (await rig.Native.UseAsync(NativeRig.TypeId, digest, null, TestContext.Current.CancellationToken))!;
        var told = await plugin.ForwardAsync(new PoolRequestContext(Target, new Dictionary<string, string>()), JsonDocument.Parse("{}").RootElement, TestContext.Current.CancellationToken);
        return told.GetString();
    }

    private static async Task<PoolCallException> RefusalAsync(NativeRig rig, string digest) =>
        (await rig.Awaiting(rig => rig.Native.UseAsync(NativeRig.TypeId, digest, null, TestContext.Current.CancellationToken)).Should().ThrowAsync<PoolCallException>()).Which;
}
