using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Reeve.Tests.Shared;

public sealed record HotPathMeasurement(
    string Name, double MedianNanoseconds, double P95Nanoseconds, double NoiseNanoseconds, long MedianAllocatedBytes, long MaxAllocatedBytes);

public sealed record HotPathComparison(HotPathMeasurement Old, HotPathMeasurement New)
{
    public IReadOnlyList<string> Regressions
    {
        get
        {
            var findings = new List<string>();
            var delta = New.MedianNanoseconds - Old.MedianNanoseconds;
            var noise = Math.Max(Old.NoiseNanoseconds, New.NoiseNanoseconds);
            if (delta > noise)
                findings.Add($"slower: +{delta:F0} ns per call beyond noise {noise:F0} ns");
            if (New.MedianAllocatedBytes > Old.MaxAllocatedBytes)
                findings.Add($"allocates more: {Old.MedianAllocatedBytes} -> {New.MedianAllocatedBytes} bytes per call");
            return findings;
        }
    }

    public string Report() =>
        $"{"",-8}{Old.Name,-24}{New.Name}\n"
        + $"{"median",-8}{Old.MedianNanoseconds,-24:F0}{New.MedianNanoseconds:F0} ns/call\n"
        + $"{"p95",-8}{Old.P95Nanoseconds,-24:F0}{New.P95Nanoseconds:F0} ns/call\n"
        + $"{"noise",-8}{Old.NoiseNanoseconds,-24:F0}{New.NoiseNanoseconds:F0} ns/call\n"
        + $"{"alloc",-8}{Old.MedianAllocatedBytes,-24}{New.MedianAllocatedBytes} bytes/call\n"
        + (Regressions.Count == 0 ? "no regression" : "REGRESSION: " + string.Join("; ", Regressions));
}

public static class HotPath
{
    public static HotPathComparison Compare(
        string oldName, Action oldCall, string newName, Action newCall, int callsPerRound = 2000, int rounds = 15)
    {
        Warm(oldCall, callsPerRound);
        Warm(newCall, callsPerRound);
        var old = new List<(double Ns, long Bytes)>();
        var @new = new List<(double Ns, long Bytes)>();
        for (var i = 0; i < rounds; i++)
        {
            if (i % 2 == 0)
            {
                old.Add(Round(oldCall, callsPerRound));
                @new.Add(Round(newCall, callsPerRound));
            }
            else
            {
                @new.Add(Round(newCall, callsPerRound));
                old.Add(Round(oldCall, callsPerRound));
            }
        }
        return new HotPathComparison(Summarise(oldName, old), Summarise(newName, @new));
    }

    public static async Task<HotPathComparison> CompareAsync(
        string oldName, Func<Task> oldCall, string newName, Func<Task> newCall, int callsPerRound = 2000, int rounds = 15)
    {
        await WarmAsync(oldCall, callsPerRound);
        await WarmAsync(newCall, callsPerRound);
        var old = new List<(double Ns, long Bytes)>();
        var @new = new List<(double Ns, long Bytes)>();
        for (var i = 0; i < rounds; i++)
        {
            if (i % 2 == 0)
            {
                old.Add(await RoundAsync(oldCall, callsPerRound));
                @new.Add(await RoundAsync(newCall, callsPerRound));
            }
            else
            {
                @new.Add(await RoundAsync(newCall, callsPerRound));
                old.Add(await RoundAsync(oldCall, callsPerRound));
            }
        }
        return new HotPathComparison(Summarise(oldName, old), Summarise(newName, @new));
    }

    internal static HotPathMeasurement Summarise(string name, IReadOnlyList<(double Ns, long Bytes)> rounds)
    {
        var times = rounds.Select(r => r.Ns).OrderBy(v => v).ToArray();
        var bytes = rounds.Select(r => r.Bytes).OrderBy(v => v).ToArray();
        return new HotPathMeasurement(
            name, Quantile(times, 0.5), times[Math.Max(0, (int)Math.Ceiling(0.95 * times.Length) - 1)],
            Quantile(times, 0.75) - Quantile(times, 0.25), (long)Quantile(bytes.Select(b => (double)b).ToArray(), 0.5), bytes[^1]);
    }

    internal static double Quantile(double[] ordered, double q)
    {
        var pos = q * (ordered.Length - 1);
        var lo = (int)Math.Floor(pos);
        var hi = (int)Math.Ceiling(pos);
        return ordered[lo] + (ordered[hi] - ordered[lo]) * (pos - lo);
    }

    private static void Warm(Action call, int calls)
    {
        for (var i = 0; i < calls; i++)
            call();
    }

    private static async Task WarmAsync(Func<Task> call, int calls)
    {
        for (var i = 0; i < calls; i++)
            await call();
    }

    private static async Task<(double Ns, long Bytes)> RoundAsync(Func<Task> call, int calls)
    {
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < calls; i++)
            await call();
        var elapsed = Stopwatch.GetElapsedTime(start);
        return (elapsed.TotalNanoseconds / calls, (GC.GetTotalAllocatedBytes(precise: true) - allocated) / calls);
    }

    private static (double Ns, long Bytes) Round(Action call, int calls)
    {
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < calls; i++)
            call();
        var elapsed = Stopwatch.GetElapsedTime(start);
        return (elapsed.TotalNanoseconds / calls, (GC.GetAllocatedBytesForCurrentThread() - allocated) / calls);
    }
}

public abstract class HotPathComparisonTestBase(ITestOutputHelper output)
{
    protected void AssertNotWorse(HotPathComparison comparison)
    {
        output.WriteLine(comparison.Report());
        Assert.True(comparison.Regressions.Count == 0, comparison.Report());
    }
}
