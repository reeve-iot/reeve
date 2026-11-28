using System.Diagnostics;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Bootstrap;
using Xunit.Abstractions;

namespace Reeve.Api.IntegrationTests.Bootstrap;

[Collection("IntegrationTests")]
public sealed class SafeModeBootTimingTests
{
    private const int RunCount = 3;
    private static readonly TimeSpan SafeModeBootOverheadLimit = TimeSpan.FromMilliseconds(50);

    private readonly ReeveApiFactory factory;
    private readonly ITestOutputHelper output;

    public SafeModeBootTimingTests(ReeveApiFactory factory, ITestOutputHelper output)
    {
        this.factory = factory;
        this.output = output;
    }

    [PerformanceFact]
    public void Safe_mode_boot_adds_no_more_than_50ms_over_normal_boot_median()
    {
        using (factory.WithWebHostBuilder(_ => { }).CreateClient())
        {
        }

        var normalSamples = new long[RunCount];
        var safeModeSamples = new long[RunCount];

        for (var i = 0; i < RunCount; i++)
        {
            normalSamples[i] = MeasureBootMs(safeMode: false);
            safeModeSamples[i] = MeasureBootMs(safeMode: true);
        }

        var normalMedian = Median(normalSamples);
        var safeMedian = Median(safeModeSamples);
        var deltaMs = safeMedian - normalMedian;

        output.WriteLine($"Normal boot samples (ms): [{string.Join(", ", normalSamples)}]; median={normalMedian}ms");
        output.WriteLine($"Safe-mode boot samples (ms): [{string.Join(", ", safeModeSamples)}]; median={safeMedian}ms");
        output.WriteLine($"Safe-mode overhead (median - median): {deltaMs}ms (allowance: {SafeModeBootOverheadLimit.TotalMilliseconds}ms)");

        deltaMs.Should().BeLessThanOrEqualTo((long)SafeModeBootOverheadLimit.TotalMilliseconds,
            $"safe-mode boot must not add more than {SafeModeBootOverheadLimit.TotalMilliseconds}ms over normal boot " +
            $"(normal median={normalMedian}ms, safe median={safeMedian}ms, delta={deltaMs}ms)");
    }

    private long MeasureBootMs(bool safeMode)
    {
        using var derived = factory.WithWebHostBuilder(builder =>
        {
            if (safeMode)
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll(typeof(ISafeModeState));
                    services.AddSingleton<ISafeModeState>(new SafeModeState(true, "timing test."));
                });
            }
        });

        var stopwatch = Stopwatch.StartNew();
        using var client = derived.CreateClient();
        stopwatch.Stop();
        return stopwatch.ElapsedMilliseconds;
    }

    private static long Median(long[] samples)
    {
        var sorted = (long[])samples.Clone();
        Array.Sort(sorted);
        return sorted[sorted.Length / 2];
    }
}
