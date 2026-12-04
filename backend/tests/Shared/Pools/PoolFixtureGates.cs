namespace Reeve.Tests.Shared;

internal static class PoolFixtureGates
{
    private static readonly string[] Prefixes = ["blockthrow:", "waitthrow:", "block:", "wait:"];

    public static IEnumerable<string> PathsIn(IEnumerable<(string Key, string Value)> config) =>
        config
            .Where(pair => pair.Key is "create" or "start" or "stop" or "dispose" or "capability")
            .Select(pair => Prefixes.FirstOrDefault(prefix => pair.Value.StartsWith(prefix, StringComparison.Ordinal)) is { } prefix ? pair.Value[prefix.Length..] : null)
            .OfType<string>()
            .Concat(config.Where(pair => pair.Key is "facade-cancel-after" or "facade-gate" or "start-gate" or "menu-gate").Select(pair => pair.Value))
            .Concat(config.Where(pair => pair.Key is "camera-gate" or "adapter-gate" or "drain-gate").Select(pair => pair.Value));

    public static void ReleaseAll(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (Directory.Exists(Path.GetDirectoryName(path)) && !File.Exists(path))
            {
                File.WriteAllText(path, "released by the rig");
            }
        }
    }

    public static bool Hangs((string Key, string Value) pair) =>
        pair.Key == "stop" && pair.Value == "hang";

    public static (string Key, string Value)[] WithStartGate((string Key, string Value)[] config, Func<string> gatePath) =>
        config.Any(pair => pair is { Key: "start", Value: "hang" }) ? [.. config, ("start-gate", gatePath())] : config;
}
