using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginDev.Observe;
using Reeve.Tests.Shared;

namespace Reeve.PluginDev.TestSupport;

internal sealed class ObserveReplayHarness : IDisposable
{
#if DEBUG
    private const string BuildConfig = "Debug";
#else
    private const string BuildConfig = "Release";
#endif

    private readonly string dir = Path.Combine(Path.GetTempPath(), "ObserveReplay_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    public static string Frames(params (string Sensor, int Value)[] readings)
    {
        var lines = readings.Select((r, i) =>
            $$$"""{"kind":"sensorReading","messageId":"m{{{i + 1}}}","receivedAtMs":{{{1_726_531_200_001L + i}}},"payload":{"sensor":"{{{r.Sensor}}}","value":{{{r.Value}}}}}""");
        return string.Join('\n', lines) + "\n";
    }

    public async Task<(int ExitCode, string Output)> ReplayAsync(string fixtureProject, string frames, string redisEndpoint,
        params string[] extra)
    {
        Directory.CreateDirectory(dir);
        var framesPath = Path.Combine(dir, "frames.jsonl");
        await File.WriteAllTextAsync(framesPath, frames);

        var captured = new StringWriter();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        Console.SetOut(captured);
        Console.SetError(captured);
        try
        {
            var exitCode = await ObserveCommand.RunAsync(
                ["replay", "--plugin", FixtureDll(fixtureProject), "--frames", framesPath, "--redis", redisEndpoint, .. extra],
                NullLogger.Instance);
            return (exitCode, captured.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    private static string FixtureDll(string project)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "backend", "tests", "Fixtures", project, "bin", BuildConfig, TestBuildOutput.FixtureTargetFramework,
            project + ".dll"));
        File.Exists(path).Should().BeTrue($"the {project} fixture must be built before this test runs");
        return path;
    }
}
