using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.NativePlugins;
using Xunit;

namespace Reeve.PluginHost.Tests.NativePlugins;

public sealed class NativeProcessTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly string root = Directory.CreateTempSubdirectory("native-process-").FullName;
    private readonly FakeTimeProvider clock = new();
    private readonly RecordingLoggerFactory log = new();
    private readonly ILogger logger;
    private readonly NativeStarter starter = new();

    public NativeProcessTests()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Native plugins run on Linux only.");
        logger = log.CreateLogger("native");
    }

    public void Dispose()
    {
        starter.Dispose();
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task A_plugin_outlives_the_thread_that_asked_for_it()
    {
        NativeProcess? process = null;
        var asking = new Thread(() =>
        {
            process = Launch("trap 'exit 7' TERM; echo ready; while :; do sleep 0.01; done");
            LineAsync("ready").GetAwaiter().GetResult();
        });
        asking.Start();
        asking.Join();

        var stop = process!.StopAsync(Patience);
        clock.Advance(Patience);
        await stop.WaitAsync(HangGuard);

        (await process.Exited).Text.Should().StartWith("The plugin's process ended with exit code 7.");
    }

    [Fact]
    public async Task The_end_of_the_starter_ends_the_plugins()
    {
        var process = Launch("echo ready; exec sleep infinity");
        await LineAsync("ready");

        starter.Dispose();

        (await process.Exited.WaitAsync(HangGuard)).Text.Should().StartWith("The plugin's process was ended by the signal SIGKILL.");
    }

    [Theory]
    [InlineData("wait", false)]
    [InlineData("wait", true)]
    [InlineData("exit 3", null)]
    public async Task The_programs_a_plugin_has_started_end_with_it(string then, bool? kill)
    {
        var process = Launch($"sleep infinity & echo $! > \"$HOME/child\"; echo ready; {then}");
        await LineAsync("ready");
        var child = (await File.ReadAllTextAsync(Path.Combine(root, "private", "child"))).Trim();

        var end = kill switch
        {
            true => process.KillAsync(),
            false => process.StopAsync(Patience),
            null => process.Exited,
        };
        while (await Task.WhenAny(end, Task.Delay(20)) != end)
        {
            clock.Advance(Patience);
        }

        using var guard = new CancellationTokenSource(HangGuard);
        while (IsRunning(child))
        {
            await Task.Delay(20, guard.Token);
        }
    }

    [Fact]
    public async Task The_exit_names_the_code_and_the_last_errors()
    {
        var process = Launch("echo output; for i in 1 2 3 4 5 6 7; do echo problem $i >&2; done; exit 3");

        (await process.Exited.WaitAsync(HangGuard)).Text.Should().Be(
            "The plugin's process ended with exit code 3. Its last errors:\nproblem 3\nproblem 4\nproblem 5\nproblem 6\nproblem 7");
    }

    [Theory]
    [InlineData("SEGV", "SIGSEGV")]
    [InlineData("ABRT", "SIGABRT")]
    [InlineData("KILL", "SIGKILL")]
    [InlineData("TERM", "SIGTERM")]
    [InlineData("XCPU", "24")]
    public async Task The_exit_names_the_signal(string sent, string named)
    {
        var process = Launch($"kill -{sent} $$");

        (await process.Exited.WaitAsync(HangGuard)).Text.Should().Be($"The plugin's process was ended by the signal {named}.");
    }

    [Fact]
    public async Task A_plugin_that_ends_by_itself_gets_no_signal()
    {
        var process = Launch("echo ready; sleep 0.05; exit 0");
        await LineAsync("ready");

        await process.StopAsync(Patience).WaitAsync(HangGuard);

        (await process.Exited).Text.Should().Be("The plugin's process ended with exit code 0.");
    }

    [Fact]
    public async Task A_plugin_that_ignores_its_end_is_killed()
    {
        var process = Launch("trap 'echo not yet' TERM; echo ready; while :; do sleep 0.01; done");
        await LineAsync("ready");

        var stop = process.StopAsync(Patience);
        clock.Advance(Patience);
        await LineAsync("not yet");
        process.Exited.IsCompleted.Should().BeFalse();
        clock.Advance(Patience);
        await stop.WaitAsync(HangGuard);

        (await process.Exited).Text.Should().StartWith("The plugin's process was ended by the signal SIGKILL.");
    }

    [Fact]
    public async Task A_stop_that_has_less_time_overtakes_an_earlier_one()
    {
        var process = Launch("trap 'echo not yet' TERM; echo ready; while :; do sleep 0.01; done");
        await LineAsync("ready");

        var patient = process.StopAsync(Patience);
        var hurried = process.StopAsync(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        await LineAsync("not yet");
        clock.Advance(TimeSpan.FromSeconds(1));
        await Task.WhenAll(patient, hurried).WaitAsync(HangGuard);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plugin_that_left_its_group_is_ended_all_the_same(bool kill)
    {
        var process = Start(NativeTestTools.LeavesItsGroup, string.Empty);
        await LineAsync("ready");

        var end = kill ? process.KillAsync() : process.StopAsync(Patience);
        using var guard = new CancellationTokenSource(HangGuard);
        while (await Task.WhenAny(end, Task.Delay(20, guard.Token)) != end)
        {
            guard.Token.ThrowIfCancellationRequested();
            clock.Advance(Patience);
        }

        (await process.Exited).Text.Should().StartWith("The plugin's process was ended by the signal SIGKILL.");
    }

    [Fact]
    public async Task What_the_plugin_prints_is_logged()
    {
        var process = Launch("echo hello; echo trouble >&2");
        await process.Exited.WaitAsync(HangGuard);

        Lines().Should().BeEquivalentTo("sonoff: hello", "sonoff: trouble");
    }

    [Fact]
    public async Task Too_many_lines_are_left_out_and_counted_when_the_next_one_is_logged()
    {
        var output = new NativeOutput("sonoff", clock, logger);

        await output.ReadAsync(new StringReader(string.Join('\n', Enumerable.Range(1, NativeOutput.LinesPerWindow + 6))));
        Lines().Should().HaveCount(NativeOutput.LinesPerWindow);
        clock.Advance(NativeOutput.Window);
        await output.ReadAsync(new StringReader("later"));

        Lines().Skip(NativeOutput.LinesPerWindow).Should().Equal("sonoff: 6 lines were left out.", "sonoff: later");
    }

    [Fact]
    public async Task A_line_without_an_end_is_cut()
    {
        var process = Launch("head -c 1000000 /dev/zero | tr '\\0' x >&2; exit 1");

        (await process.Exited.WaitAsync(HangGuard)).Text.Length.Should().BeLessThan(6 * NativeOutput.LineLength);
    }

    private static bool IsRunning(string process)
    {
        try
        {
            return File.ReadAllText($"/proc/{process}/stat").Split(") ")[1][0] != 'Z';
        }
        catch (Exception exception) when (exception is IOException)
        {
            return false;
        }
    }

    private IEnumerable<string> Lines() => log.Entries.Select(static record => record.Message);

    private Task LineAsync(string line) => log.WaitForAsync(entry => entry.Message == $"sonoff: {line}");

    private NativeProcess Launch(string script) => Start(NativeTestTools.Launcher, script);

    private NativeProcess Start(string launcher, string script)
    {
        var privateDirectory = Directory.CreateDirectory(Path.Combine(root, "private")).FullName;
        var command = new NativeCommand(launcher, privateDirectory, root, root, 0, new Dictionary<string, string>(), "/bin/bash", ["-c", script]);
        return NativeProcess.Start(starter, command, "sonoff", clock, logger);
    }
}
