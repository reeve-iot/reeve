using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using AwesomeAssertions;
using Xunit;

namespace Reeve.PluginHost.Tests.NativePlugins;

public sealed class LauncherTests : IDisposable
{
    private const int LauncherFailed = 126;
    private const string Shell = "/bin/bash";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly string root = Directory.CreateTempSubdirectory("launcher-").FullName;
    private readonly string privateDirectory;
    private readonly string build;
    private readonly string library;

    public LauncherTests()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Native plugins run on Linux only.");
        privateDirectory = Directory.CreateDirectory(Path.Combine(root, "private")).FullName;
        build = Directory.CreateDirectory(Path.Combine(root, "build")).FullName;
        library = Directory.CreateDirectory(Path.Combine(root, "library")).FullName;
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public async Task The_plugin_sees_only_the_environment_it_is_given()
    {
        var run = await LaunchAsync(0, ["REEVE_SOCKET=/s", "TZ=Europe/Berlin"], "/usr/bin/env");

        run.Exit.Should().Be(0, run.Error);
        run.Lines.Should().BeEquivalentTo(
            $"HOME={privateDirectory}",
            $"TMPDIR={privateDirectory}",
            $"LD_LIBRARY_PATH={library}:{build}",
            "REEVE_SOCKET=/s",
            "TZ=Europe/Berlin");
    }

    [Fact]
    public async Task Arguments_reach_the_plugin_unchanged()
    {
        var run = await LaunchAsync(0, [], "/usr/bin/printf", "%s\\n", "a b", "", "--", "X=1");

        run.Lines.Should().Equal("a b", "", "--", "X=1");
    }

    [Fact]
    public async Task Memory_stack_core_dumps_and_priority_are_limited()
    {
        var run = await LaunchAsync(64 << 20, [], Shell, "-c", "ulimit -Sd; ulimit -Hd; ulimit -Ss; ulimit -Hc; nice; exec cat /proc/self/oom_score_adj");

        run.Lines.Should().Equal("65536", "65536", "1024", "0", "5", "800");
    }

    [Fact]
    public async Task A_limit_of_zero_leaves_the_memory_unlimited()
    {
        var run = await LaunchAsync(0, [], Shell, "-c", "ulimit -Sd");

        run.Lines.Should().Equal("unlimited");
    }

    [Fact]
    public async Task A_plugin_over_its_memory_limit_gets_no_more_memory()
    {
        string[] take = ["/usr/bin/dd", "if=/dev/zero", "of=/dev/null", "bs=64M", "count=1"];

        (await LaunchAsync(32 << 20, [], take)).Exit.Should().Be(1);
        (await LaunchAsync(128 << 20, [], take)).Exit.Should().Be(0);
    }

    [Fact]
    public async Task A_pool_that_the_kernel_ends_even_earlier_hands_its_score_on()
    {
        var run = await RunAsync([Shell, "-c", "echo 900 > /proc/self/oom_score_adj; exec \"$@\"", "sh", .. Command(0, [], "/usr/bin/cat", "/proc/self/oom_score_adj")]);

        run.Lines.Should().Equal(["900"], run.Error);
    }

    [Fact]
    public async Task Open_files_of_the_pool_are_not_handed_on()
    {
        var run = await RunAsync([Shell, "-c", "exec 7</etc/passwd; exec \"$@\"", "sh", .. Command(0, [], "/usr/bin/ls", "/proc/self/fd")]);

        run.Lines.Should().NotContain("7").And.Contain("2");
    }

    [Fact]
    public async Task Files_of_the_pool_that_cannot_be_closed_stop_the_start()
    {
        var run = await RunAsync([NativeTestTools.WithoutCloseRange, .. Command(0, [], "/usr/bin/true")]);

        run.Exit.Should().Be(LauncherFailed);
        run.Error.Should().Contain("open files of the pool cannot be closed");
    }

    [Fact]
    public async Task The_plugin_leads_a_process_group_of_its_own()
    {
        var run = await LaunchAsync(0, [], "/usr/bin/cut", "-d ", "-f1,5", "/proc/self/stat");

        var ids = run.Output.Trim().Split(' ');
        ids[1].Should().Be(ids[0]);
    }

    [Fact]
    public async Task No_program_of_the_plugin_can_leave_its_process_group()
    {
        var run = await LaunchAsync(0, [], Shell, "-c", """
            /usr/bin/setsid --fork --wait /usr/bin/echo a session of its own 2>/dev/null || echo no session
            set -m
            sleep infinity 2>/dev/null &
            kill -0 -- -$! 2>/dev/null || echo no group
            kill -9 $!
            """);

        run.Lines.Should().Equal("no session", "no group");
    }

    [Fact]
    public async Task No_call_of_another_architecture_leaves_the_process_group_either()
    {
        var program = Path.Combine(build, "foreign-calls");
        File.Copy(NativeTestTools.ForeignCalls, program);

        var run = await LaunchAsync(0, [], program);

        run.Lines.Should().HaveCount(2).And.NotContain(line => line.EndsWith("not refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_plugin_reads_its_build_and_writes_only_to_its_private_directory()
    {
        RequireLandlock(1);
        await File.WriteAllTextAsync(Path.Combine(build, "part"), "from the build");
        await File.WriteAllTextAsync(Path.Combine(root, "secret"), "of another plugin");

        var run = await LaunchAsync(0, [], Shell, "-c", """
            echo mine > "$HOME/file" && mkdir "$HOME/a" "$HOME/b" && mv "$HOME/file" "$HOME/a/" && mv "$HOME/a/file" "$HOME/b/" && cat "$HOME/b/file"
            cat "$1/build/part"; echo
            echo changed > "$1/build/part" || echo build is read-only
            cat "$1/secret" || echo other files are closed
            ls "$1" || echo other directories are closed
            """, "sh", root);

        run.Lines.Should().Equal("mine", "from the build", "build is read-only", "other files are closed", "other directories are closed");
    }

    [Fact]
    public async Task A_python_plugin_reads_the_python_of_the_pool_and_cannot_change_it()
    {
        RequireLandlock(1);
        var python = Directory.CreateDirectory(Path.Combine(root, "python")).FullName;
        await File.WriteAllTextAsync(Path.Combine(python, "module"), "from python");
        const string Script = "cat \"$1/module\" && echo && { echo changed > \"$1/module\" || echo python is read-only; }";

        var given = await LaunchAsync(0, [$"REEVE_PYTHON_HOME={python}"], Shell, "-c", Script, "sh", python);
        var without = await LaunchAsync(0, [], Shell, "-c", Script, "sh", python);

        given.Lines.Should().Equal("from python", "python is read-only");
        without.Lines.Should().BeEmpty();
    }

    [Fact]
    public async Task The_plugin_cannot_read_the_environment_of_the_pool()
    {
        RequireLandlock(1);

        var run = await LaunchAsync(0, [], "/usr/bin/cat", $"/proc/{Environment.ProcessId}/environ");

        run.Exit.Should().Be(1);
        run.Output.Should().BeEmpty();
    }

    [Fact]
    public async Task The_plugin_cannot_signal_the_pool()
    {
        RequireLandlock(6);

        var run = await LaunchAsync(0, [], Shell, "-c", $"kill -0 {Environment.ProcessId} || echo refused; kill -0 $$ && echo itself");

        run.Lines.Should().Equal("refused", "itself");
    }

    [Fact]
    public async Task The_plugin_ends_with_the_pool()
    {
        using var pool = Start([Shell, "-c", "\"$@\" & echo started; wait", "sh", .. Command(0, [], Shell, "-c", "echo ready; exec sleep infinity")]);
        (await pool.StandardOutput.ReadLineAsync().WaitAsync(HangGuard)).Should().BeOneOf("started", "ready");
        (await pool.StandardOutput.ReadLineAsync().WaitAsync(HangGuard)).Should().BeOneOf("started", "ready");

        pool.Kill();

        (await pool.StandardOutput.ReadToEndAsync().WaitAsync(HangGuard)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_program_for_another_architecture_is_named_as_such()
    {
        const ushort arm64 = 183;
        const ushort x64 = 62;
        var other = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? x64 : arm64;

        var run = await LaunchAsync(0, [], Executable(Elf(other)));

        run.Exit.Should().Be(LauncherFailed);
        run.Error.Should().Contain("built for another architecture");
    }

    [Fact]
    public async Task A_file_that_is_no_program_is_named_as_such()
    {
        var run = await LaunchAsync(0, [], Executable("#!/bin/sh\necho no program\n"u8.ToArray()));

        run.Exit.Should().Be(LauncherFailed);
        run.Error.Should().Contain("is not a 64-bit ELF program");
        run.Output.Should().BeEmpty();
    }

    [Fact]
    public async Task A_missing_program_is_named()
    {
        var missing = Path.Combine(build, "missing");

        var run = await LaunchAsync(0, [], missing);

        run.Exit.Should().Be(LauncherFailed);
        run.Error.Should().Contain(missing).And.Contain("No such file or directory");
    }

    [Fact]
    public async Task A_missing_private_directory_is_named()
    {
        Directory.Delete(privateDirectory);

        var run = await LaunchAsync(0, [], "/usr/bin/true");

        run.Exit.Should().Be(LauncherFailed);
        run.Error.Should().Contain(privateDirectory).And.Contain("No such file or directory");
    }

    [Theory]
    [InlineData]
    [InlineData("/a", "/b", "/c", "64M", "--", "/usr/bin/true")]
    [InlineData("/a", "/b", "/c", "-1", "--", "/usr/bin/true")]
    [InlineData("/a", "/b", "/c", "0", "/usr/bin/true")]
    [InlineData("/a", "/b", "/c", "0", "--")]
    public async Task Arguments_that_make_no_sense_are_refused_with_the_usage(params string[] arguments)
    {
        var run = await RunAsync([NativeTestTools.Launcher, .. arguments]);

        run.Exit.Should().Be(LauncherFailed);
        run.Error.Should().Contain("usage: reeve-launch");
    }

    private static void RequireLandlock(int version)
    {
        using var check = Start([NativeTestTools.Launcher, "--landlock"]);
        var offered = int.Parse(check.StandardOutput.ReadToEnd(), CultureInfo.InvariantCulture);
        Assert.SkipUnless(offered >= version, $"The kernel offers version {offered} of Landlock and this test needs {version}.");
    }

    private static byte[] Elf(ushort machine)
    {
        var header = new byte[64];
        "\u007fELF\u0002\u0001\u0001"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(16), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(18), machine);
        return header;
    }

    private static async Task<Run> RunAsync(string[] command)
    {
        using var process = Start(command);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(HangGuard);
        return new Run(process.ExitCode, await output, await error);
    }

    private static Process Start(string[] command)
    {
        var start = new ProcessStartInfo(command[0], command[1..]) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["REEVE_POOL_TOKEN"] = "secret";
        return Process.Start(start)!;
    }

    private string Executable(byte[] content)
    {
        var path = Path.Combine(build, "plugin");
        File.WriteAllBytes(path, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        return path;
    }

    private Task<Run> LaunchAsync(long dataLimit, string[] environment, params string[] program) =>
        RunAsync(Command(dataLimit, environment, program));

    private string[] Command(long dataLimit, string[] environment, params string[] program) =>
        [NativeTestTools.Launcher, privateDirectory, build, library, dataLimit.ToString(CultureInfo.InvariantCulture), .. environment, "--", .. program];

    private sealed record Run(int Exit, string Output, string Error)
    {
        public string[] Lines => Output.Length == 0 ? [] : Output.TrimEnd('\n').Split('\n');
    }
}
