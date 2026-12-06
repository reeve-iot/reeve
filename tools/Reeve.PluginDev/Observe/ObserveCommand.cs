using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.PluginDev.Observe;

internal static class ObserveExitCodes
{
    public const int Pass = 0;
    public const int Usage = 2;
    public const int Contract = 3;
}

internal static class ObserveCommand
{
    public const int DefaultTimeoutSeconds = ObserveReplayOptions.DefaultTimeoutSeconds;

    internal const string Usage = "Usage: reeve-plugindev observe replay --plugin <dll> --frames <frames.jsonl> "
        + "--redis <host:port> [--instance <guid>] [--timeout-seconds 30] [--batch-interval-ms 5] [--poll-ms 20] "
        + "[--allow-shared-redis].";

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
        string redis;
        Guid instanceId;
        ObserveReplayOptions options;
        try
        {
            pluginPath = Path.GetFullPath(parsed.Require("plugin"));
            framesPath = Path.GetFullPath(parsed.Require("frames"));
            redis = parsed.Require("redis");
            instanceId = parsed.TryGetValue("instance", out var raw) ? Guid.Parse(raw) : Guid.NewGuid();
            options = new ObserveReplayOptions(
                TimeSpan.FromSeconds(Number(parsed, "timeout-seconds", ObserveReplayOptions.DefaultTimeoutSeconds)),
                Number(parsed, "batch-interval-ms", ObserveReplayOptions.DefaultBatchIntervalMs),
                Number(parsed, "poll-ms", ObserveReplayOptions.DefaultPollMs),
                parsed.TryGetValue("allow-shared-redis", out var allow)
                    && !string.Equals(allow, "false", StringComparison.OrdinalIgnoreCase));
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

        IReadOnlyList<ObserveFrame> frames;
        try
        {
            frames = ObserveFrames.Read(framesPath);
        }
        catch (ObserveFramesException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ObserveExitCodes.Usage;
        }

        ObservePluginCopy owner;
        ObservePluginCopy follower;
        try
        {
            owner = ObservePluginCopy.Load(pluginPath, "owner", instanceId, log, follower: false);
            follower = ObservePluginCopy.Load(pluginPath, "follower", instanceId, log, follower: true);
        }
        catch (ObservePluginException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ObserveExitCodes.Usage;
        }

        await using (owner)
        await using (follower)
        {
            if (owner.Checkpoints is null || follower.Checkpoints is null)
            {
                Console.Error.WriteLine(
                    $"{owner.PluginTypeId} does not implement {nameof(IAdapterObservationCheckpointSource)}: without it there is no state to compare against the owner's, and no way for a replica to close a gap.");
                return ObserveExitCodes.Usage;
            }

            var runner = new ObserveReplayRunner(owner, follower, log);
            ObserveReplayReport report;
            try
            {
                report = await runner.RunAsync(redis, instanceId, owner.PluginTypeId, frames, options, CancellationToken.None);
            }
            catch (ObserveReplayException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return ex.ExitCode;
            }

            Print(report, owner.PluginTypeId, pluginPath, redis, instanceId);
            return report.Passed ? ObserveExitCodes.Pass : ObserveExitCodes.Contract;
        }
    }

    private static int Number(IReadOnlyDictionary<string, string> args, string key, int fallback) =>
        args.TryGetValue(key, out var raw) ? int.Parse(raw) : fallback;

    private static void Print(ObserveReplayReport report, string pluginTypeId, string pluginPath, string redis, Guid instanceId)
    {
        Console.WriteLine($"Replay of {pluginTypeId} ({Path.GetFileName(pluginPath)}) against {redis}");
        Line("instance", instanceId.ToString());
        Line("frames replayed", report.FramesReplayed.ToString());
        Line("replicated", report.FramesReplicated.ToString());
        Line("observations", report.ObservationsDelivered.ToString());
        Line("gaps", report.Gaps.Count == 0
            ? "none"
            : string.Join(", ", report.Gaps.Select(g => $"{g.Reason} x{g.Count}")));

        var failures = Failures(report).ToList();
        for (var i = 0; i < failures.Count; i++) Line(i == 0 ? "verdict" : "also", $"FAIL — {failures[i]}");
        if (failures.Count == 0) Line("verdict", "PASS — the follower caused no effect and its state matches the owner's");
    }

    private static IEnumerable<string> Failures(ObserveReplayReport report)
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
