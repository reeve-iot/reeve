using System.Globalization;
using System.Text.Json;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.ObservationLoad;

internal sealed class BenchArgs
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private BenchArgs(IReadOnlyDictionary<string, string> flags)
    {
        Role = Required(flags, "role");
        Redis = flags.GetValueOrDefault("redis", "127.0.0.1:56379");
        Seconds = Int(flags, "seconds", 30);
        Instances = Int(flags, "instances", 1);
        Rate = Double(flags, "rate", 10);
        Size = Int(flags, "size", 300);
        PollMs = Int(flags, "poll-ms", 250);
        LagMs = Int(flags, "lag-ms", 0);
        IdFile = flags.GetValueOrDefault("id-file");
        WorkloadId = flags.GetValueOrDefault("workload-id", "bench.workload");
        OpenTimeoutSeconds = Int(flags, "open-timeout-s", 60);
        ConsumerDelayMs = Int(flags, "consumer-delay-ms", 0);
        DispatchMs = Int(flags, "dispatch-ms", 0);
        DrainTimeoutSeconds = Int(flags, "drain-timeout-s", 30);
        CheckpointBytes = Int(flags, "checkpoint-bytes", 4096);
        CheckpointSeconds = Int(flags, "checkpoint-seconds", 5);
        Options = Parse(flags.GetValueOrDefault("options"), PollMs, CheckpointSeconds);
        if (LagMs > 0 && Options.ReaderMode != ObservationReaderMode.Polling)
            throw new ArgumentException("--lag-ms only expresses a slowed manual poll loop, which only ReaderMode " +
                                         "Polling runs; on Interrupt or Adaptive it would be silently ignored.");
    }

    public string Role { get; }

    public string Redis { get; }

    public int Seconds { get; }

    public int Instances { get; }

    public double Rate { get; }

    public int Size { get; }

    public int PollMs { get; }

    public int LagMs { get; }

    public string? IdFile { get; }

    public string WorkloadId { get; }

    public int OpenTimeoutSeconds { get; }

    public int DrainTimeoutSeconds { get; }

    public int ConsumerDelayMs { get; }

    public int DispatchMs { get; }

    public int CheckpointBytes { get; }

    public int CheckpointSeconds { get; }

    public WorkloadObservationReplicationOptions Options { get; }

    public static BenchArgs Parse(string[] argv)
    {
        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        var i = 0;
        while (i < argv.Length)
        {
            if (!argv[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Expected a --flag, got '{argv[i]}'.");
            if (i + 1 >= argv.Length) throw new ArgumentException($"Flag '{argv[i]}' has no value.");
            flags[argv[i][2..]] = argv[i + 1];
            i += 2;
        }

        return new BenchArgs(flags);
    }

    public IReadOnlyList<Guid> InstanceIds()
    {
        if (IdFile is { Length: > 0 } path && File.Exists(path))
        {
            var ids = File.ReadAllLines(path)
                .Where(line => line.Trim().Length > 0)
                .Select(line => Guid.Parse(line.Trim()))
                .ToList();
            if (ids.Count > 0) return ids;
        }

        var fresh = Enumerable.Range(0, Instances).Select(_ => Guid.NewGuid()).ToList();
        if (IdFile is { Length: > 0 } target)
            File.WriteAllLines(target, fresh.Select(id => id.ToString("D")));
        return fresh;
    }

    private static WorkloadObservationReplicationOptions Parse(string? json, int pollMs, int checkpointSeconds)
    {
        var overrides = string.IsNullOrWhiteSpace(json)
            ? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, Json)
              ?? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var merged = new Dictionary<string, JsonElement>(overrides, StringComparer.OrdinalIgnoreCase);
        merged.TryAdd("PollIntervalMilliseconds", JsonSerializer.SerializeToElement(pollMs));
        merged.TryAdd("CheckpointIntervalSeconds", JsonSerializer.SerializeToElement(checkpointSeconds));
        var options = JsonSerializer.Deserialize<WorkloadObservationReplicationOptions>(
            JsonSerializer.Serialize(merged, Json), Json);
        return options ?? throw new ArgumentException("The --options JSON did not bind to any options.");
    }

    private static string Required(IReadOnlyDictionary<string, string> flags, string name) =>
        flags.TryGetValue(name, out var value) ? value : throw new ArgumentException($"--{name} is required.");

    private static int Int(IReadOnlyDictionary<string, string> flags, string name, int fallback) =>
        flags.TryGetValue(name, out var value) ? int.Parse(value) : fallback;

    private static double Double(IReadOnlyDictionary<string, string> flags, string name, double fallback) =>
        flags.TryGetValue(name, out var value) ? double.Parse(value, CultureInfo.InvariantCulture) : fallback;
}
