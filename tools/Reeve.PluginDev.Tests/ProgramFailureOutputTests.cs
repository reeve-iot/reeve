using AwesomeAssertions;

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
    [InlineData("observe")]
    public async Task Help_on_a_command_prints_the_usage_and_succeeds(string command)
    {
        var (exitCode, output, error) = await RunAsync(command, "--help");

        exitCode.Should().Be(0, error);
        output.Should().Contain("Usage:").And.Contain("reeve-plugindev validate");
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
