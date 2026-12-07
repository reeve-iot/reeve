using Microsoft.Extensions.Logging;
using Reeve.PluginObservation;

namespace Reeve.PluginDev.Observe;

internal static class ObserveExitCodes
{
    public const int Pass = 0;
    public const int Usage = 2;
    public const int Contract = 3;
}

public static class ObserveCommand
{
    public const int DefaultTimeoutSeconds = 30;

    private const int MaximumTimeoutSeconds = 86_400;

    internal const string Usage = "Usage: reeve-plugindev observe replay --plugin <dll> --frames <frames.jsonl> "
        + "[--instance <guid>] [--timeout-seconds 30].";

    private static readonly string[] TransportFlags = ["redis", "allow-shared-redis", "batch-interval-ms", "poll-ms"];

    public static Task<int> RunAsync(string[] args, ILogger log)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine(Usage);
            return Task.FromResult(ObserveExitCodes.Usage);
        }

        return args[0] switch
        {
            "replay" => ReplayAsync(args[1..], log),
            var verb => UnknownVerb(verb),
        };
    }

    private static Task<int> UnknownVerb(string verb)
    {
        Console.Error.WriteLine($"Unknown 'observe' verb '{verb}'. Expected 'replay'.");
        return Task.FromResult(ObserveExitCodes.Usage);
    }

    private static async Task<int> ReplayAsync(string[] args, ILogger log)
    {
        var parsed = CommandLineArgs.Parse(args);
        string pluginPath;
        string framesPath;
        Guid instanceId;
        TimeSpan observerTimeout;
        try
        {
            if (TransportFlags.FirstOrDefault(parsed.ContainsKey) is { } removed)
                throw new ArgumentException(
                    $"--{removed} is not an option of the replay: it runs in memory and does not cover the transport between replicas, which is the host's.");
            pluginPath = Path.GetFullPath(parsed.Require("plugin"));
            framesPath = Path.GetFullPath(parsed.Require("frames"));
            instanceId = parsed.TryGetValue("instance", out var raw) ? Guid.Parse(raw) : Guid.NewGuid();
            var timeoutSeconds = parsed.TryGetValue("timeout-seconds", out var seconds) ? int.Parse(seconds) : DefaultTimeoutSeconds;
            if (timeoutSeconds is < 1 or > MaximumTimeoutSeconds)
                throw new ArgumentException($"--timeout-seconds must be between 1 and {MaximumTimeoutSeconds}.");
            observerTimeout = TimeSpan.FromSeconds(timeoutSeconds);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            Console.Error.WriteLine($"{ex.Message}{Environment.NewLine}{Usage}");
            return ObserveExitCodes.Usage;
        }

        if (!File.Exists(pluginPath))
        {
            Console.Error.WriteLine($"Plugin DLL not found: {pluginPath}");
            return ObserveExitCodes.Usage;
        }
        if (!File.Exists(framesPath))
        {
            Console.Error.WriteLine($"Frames file not found: {framesPath}");
            return ObserveExitCodes.Usage;
        }

        IReadOnlyList<ReplayFrame> frames;
        try
        {
            frames = ObserveFrames.Read(framesPath);
        }
        catch (ObserveFramesException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ObserveExitCodes.Usage;
        }

        ObservationReplayReport report;
        try
        {
            report = await ObservationReplay.RunAsync(pluginPath, instanceId, frames, observerTimeout, log, CancellationToken.None);
        }
        catch (ObservationReplayException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ex.Failure == ObservationReplayFailure.Unusable ? ObserveExitCodes.Usage : ObserveExitCodes.Contract;
        }

        Print(report, pluginPath, instanceId);
        return report.Passed ? ObserveExitCodes.Pass : ObserveExitCodes.Contract;
    }

    private static void Print(ObservationReplayReport report, string pluginPath, Guid instanceId)
    {
        Console.WriteLine($"Replay of {report.PluginTypeId} ({Path.GetFileName(pluginPath)}) in memory");
        Line("instance", instanceId.ToString());
        Line("frames replayed", report.FramesReplayed.ToString());
        Line("replicated", report.FramesReplicated.ToString());
        Line("observations", report.ObservationsDelivered.ToString());

        var failures = Failures(report).ToList();
        for (var i = 0; i < failures.Count; i++) Line(i == 0 ? "verdict" : "also", $"FAIL — {failures[i]}");
        if (failures.Count == 0) Line("verdict", "PASS — the follower caused no effect and its state matches the owner's");
    }

    private static IEnumerable<string> Failures(ObservationReplayReport report)
    {
        if (report.FollowerEffect is { } member)
            yield return $"the follower called {member}, which causes an effect the owner's ingestor already caused";
        if (!report.Replicated)
            yield return $"the follower applied {report.ObservationsDelivered} of the {report.FramesReplicated} "
                + $"replicated frames ({report.ObservationsFailed} threw), so nothing here says its state was built from them";
        if (report.CheckpointProblem is { } problem)
            yield return problem;
        if (report.Difference is { } difference)
            yield return $"the follower's state differs from the owner's at {difference.Path}: owner {difference.Owner}, follower {difference.Follower}";
    }

    private static void Line(string label, string value) => Console.WriteLine($"  {label,-17}: {value}");
}
