using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.NativePlugins;

public sealed class NativeLaunchTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly string build = Directory.CreateTempSubdirectory("native-build-").FullName;
    private readonly FakeTimeProvider clock = new();
    private readonly RecordingLoggerFactory log = new();
    private readonly NativeStarter starter = new();

    public NativeLaunchTests() => Assert.SkipUnless(OperatingSystem.IsLinux(), "Native plugins run on Linux only.");

    public void Dispose()
    {
        starter.Dispose();
        Directory.Delete(build, recursive: true);
    }

    [Fact]
    public async Task A_program_that_ends_before_it_connects_is_refused_with_its_exit()
    {
        var refused = await StartingAsync("/usr/bin/false").Awaiting(static start => start).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard);

        refused.Which.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        refused.Which.Message.Should().StartWith("The plugin's process ended with exit code 1.");
    }

    [Fact]
    public async Task A_program_without_the_execute_bit_is_started_all_the_same()
    {
        var program = Copy("/usr/bin/false", UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var refused = await StartAsync(program).Awaiting(static start => start).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard);

        refused.Which.Message.Should().StartWith("The plugin's process ended with exit code 1.");
    }

    [Fact]
    public async Task A_program_that_never_connects_is_ended_after_the_patience()
    {
        var start = StartingAsync("/usr/bin/yes");
        await log.WaitForAsync(static entry => entry.Message == "sonoff: y");

        clock.Advance(NativeLaunch.StartPatience);

        (await start.Awaiting(static start => start).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard))
            .Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_caller_that_gives_up_ends_the_program()
    {
        using var caller = new CancellationTokenSource();
        var start = StartingAsync("/usr/bin/yes", caller.Token);
        await log.WaitForAsync(static entry => entry.Message == "sonoff: y");

        await caller.CancelAsync();

        await start.Awaiting(static start => start).Should().ThrowAsync<OperationCanceledException>().WaitAsync(HangGuard);
    }

    private Task<NativeLaunch> StartingAsync(string program, CancellationToken cancellationToken = default) =>
        StartAsync(Copy(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), cancellationToken);

    private Task<NativeLaunch> StartAsync(string executable, CancellationToken cancellationToken = default) =>
        NativeLaunch.StartAsync(NativePluginSettings.Default, starter, "sonoff", build, executable, clock, log.CreateLogger("native"), cancellationToken);

    private string Copy(string program, UnixFileMode mode)
    {
        var copy = Path.Combine(build, "plugin");
        File.Copy(program, copy);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(copy, mode);
        }

        return Path.GetFileName(copy);
    }
}
