using AwesomeAssertions;
using Microsoft.Extensions.Logging;

namespace Reeve.PluginDev.Tests;

public sealed class ProgramFailureOutputTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Reeve PluginDev Program " + Guid.NewGuid().ToString("N"));

    public ProgramFailureOutputTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_validate_failure_is_on_standard_error_when_Main_returns()
    {
        var missing = Path.Combine(root, "reeve-plugin.json");

        var (exitCode, output, error) = await RunAsync("validate", "--manifest", missing, "--dll", Path.Combine(root, "Plugin.dll"));

        exitCode.Should().Be(2);
        error.Should().Contain("Manifest not found").And.Contain(missing);
        output.Should().NotContain("Manifest not found");
    }

    [Fact]
    public async Task A_test_failure_is_on_standard_error_when_Main_returns()
    {
        var (exitCode, _, error) = await RunAsync("test", "--project", root);

        exitCode.Should().Be(2);
        error.Should().Contain("Tests folder not found");
    }

    [Theory]
    [InlineData("validate")]
    [InlineData("watch")]
    [InlineData("test")]
    [InlineData("deploy")]
    public async Task Help_on_a_command_prints_the_tool_usage_and_succeeds(string command)
    {
        var (exitCode, output, error) = await RunAsync(command, "--help");

        exitCode.Should().Be(0, error);
        output.Should().Contain("Usage:").And.Contain("reeve-plugindev validate");
        error.Should().BeEmpty();
    }

    [Theory]
    [InlineData("deploy", "validate", "reeve-plugindev validate")]
    [InlineData("deploy", "render", "reeve-plugindev validate")]
    [InlineData("observe", "replay", "observe replay --plugin")]
    public async Task Help_on_a_subcommand_prints_the_usage_and_succeeds(string command, string verb, string expected)
    {
        var (exitCode, output, error) = await RunAsync(command, verb, "--help");

        exitCode.Should().Be(0, error);
        output.Should().Contain(expected);
        error.Should().BeEmpty();
    }

    [Fact]
    public async Task Help_on_observe_prints_its_own_usage_and_succeeds()
    {
        var (exitCode, output, error) = await RunAsync("observe", "--help");

        exitCode.Should().Be(0, error);
        output.Should().Contain("observe replay --plugin").And.NotContain("reeve-plugindev validate");
        error.Should().BeEmpty();
    }

    [Theory]
    [InlineData("validate", "-h")]
    [InlineData("validate", "help")]
    [InlineData("deploy", "-h")]
    [InlineData("deploy", "help")]
    public async Task The_help_aliases_print_the_usage_and_succeed(string command, string alias)
    {
        var (exitCode, output, error) = await RunAsync(command, alias);

        exitCode.Should().Be(0, error);
        output.Should().Contain("reeve-plugindev validate");
    }

    [Theory]
    [InlineData("deploy", "validate", "-h", "reeve-plugindev validate")]
    [InlineData("deploy", "render", "help", "reeve-plugindev validate")]
    [InlineData("observe", "replay", "-h", "observe replay --plugin")]
    public async Task The_help_aliases_work_after_a_subcommand(string command, string verb, string alias, string expected)
    {
        var (exitCode, output, error) = await RunAsync(command, verb, alias);

        exitCode.Should().Be(0, error);
        output.Should().Contain(expected);
    }

    [Theory]
    [InlineData("declare", "--help", "reeve-plugindev declare --manifest <path>")]
    [InlineData("declare", "-h", "reeve-plugindev declare --manifest <path>")]
    [InlineData("pack", "--help", "reeve-plugindev pack --project <plugin.csproj>")]
    [InlineData("pack", "help", "reeve-plugindev pack --project <plugin.csproj>")]
    public async Task Help_on_declare_and_pack_prints_their_own_usage(string command, string flag, string expected)
    {
        var (exitCode, output, error) = await RunAsync(command, flag);

        exitCode.Should().Be(0, error);
        output.Should().Contain(expected).And.NotContain("reeve-plugindev validate");
    }

    [Theory]
    [InlineData("foo", "--help")]
    [InlineData("foo", "-h")]
    [InlineData("foo", "help")]
    public async Task An_unknown_command_with_help_is_still_unknown(string command, string flag)
    {
        var (exitCode, output, error) = await RunAsync(command, flag);

        exitCode.Should().Be(2);
        error.Should().Contain($"Unknown subcommand '{command}'");
        output.Should().BeEmpty();
    }

    [Fact]
    public async Task An_argument_value_that_reads_help_is_not_the_flag()
    {
        var (exitCode, output, error) = await RunAsync("validate", "--manifest=--help", "--dll", Path.Combine(root, "Plugin.dll"));

        exitCode.Should().Be(2);
        output.Should().NotContain("Usage:");
        error.Should().Contain("Manifest not found");
    }

    [Fact]
    public void The_logger_has_written_the_line_when_Log_returns()
    {
        var error = new StringWriter();
        var previous = Console.Error;
        Console.SetError(error);
        try
        {
            var logger = new StandardErrorLoggerProvider().CreateLogger("category");

            logger.LogError(new InvalidOperationException("boom"), "the failure {Name}", "text");

            error.ToString().Should().Contain("fail: the failure text").And.Contain("InvalidOperationException: boom");
        }
        finally
        {
            Console.SetError(previous);
        }
    }

    [Theory]
    [InlineData("validate", "manifest")]
    [InlineData("watch", "project")]
    [InlineData("test", "project")]
    public async Task A_missing_argument_prints_one_line_and_the_usage_without_a_stack_trace(string command, string argument)
    {
        var (exitCode, _, error) = await RunAsync(command);

        exitCode.Should().Be(1);
        error.Should().Contain($"Missing required --{argument} argument.").And.Contain("Usage:");
        error.Should().NotContain("at Reeve.PluginDev");
        error.Split('\n').Count(line => line.Contains("Missing required")).Should().Be(1);
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var previousOutput = Console.Out;
        var previousError = Console.Error;
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var exitCode = await Program.Main(args);
            return (exitCode, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }
    }
}
