using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneHardwareProbeCacheTests
{
    private static readonly DateTimeOffset Probed = new(2026, 9, 8, 12, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset LaterOn = Probed.AddMinutes(3);

    private static readonly IReadOnlyList<MediaPlaneHardwareProbeEntry> SomeEntries =
        [new MediaPlaneHardwareProbeEntry("h264", "vaapi", true, "h264_vaapi")];

    private static Task<IReadOnlyList<MediaPlaneHardwareProbeEntry>?> Answered() =>
        Task.FromResult<IReadOnlyList<MediaPlaneHardwareProbeEntry>?>(SomeEntries);

    private static Task<IReadOnlyList<MediaPlaneHardwareProbeEntry>?> NoAnswer() =>
        Task.FromResult<IReadOnlyList<MediaPlaneHardwareProbeEntry>?>(null);

    private static ISystemClock ClockAt(params DateTimeOffset[] instants)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(instants[0], instants[1..]);
        return clock;
    }

    private static ISystemClock Clock => ClockAt(Probed);

    private static IHostEnvironment Env
    {
        get
        {
            var environment = Substitute.For<IHostEnvironment>();
            environment.EnvironmentName.Returns("Development");
            return environment;
        }
    }

    [Fact]
    public async Task A_second_read_inside_the_window_does_not_probe_again()
    {
        var probes = 0;
        var cache = new MediaPlaneHardwareProbeCache(new MemoryCache(new MemoryCacheOptions()), Clock, Env);

        await cache.GetAsync(refresh: false, _ => { probes++; return Answered(); }, default);
        await cache.GetAsync(refresh: false, _ => { probes++; return Answered(); }, default);

        probes.Should().Be(1);
    }

    [Fact]
    public async Task An_explicit_refresh_probes_again()
    {
        var probes = 0;
        var cache = new MediaPlaneHardwareProbeCache(new MemoryCache(new MemoryCacheOptions()), Clock, Env);

        await cache.GetAsync(refresh: false, _ => { probes++; return Answered(); }, default);
        await cache.GetAsync(refresh: true, _ => { probes++; return Answered(); }, default);

        probes.Should().Be(2);
    }

    [Fact]
    public async Task A_probe_that_answered_nothing_is_not_cached()
    {
        var probes = 0;
        var cache = new MediaPlaneHardwareProbeCache(new MemoryCache(new MemoryCacheOptions()), Clock, Env);

        await cache.GetAsync(refresh: false, _ => { probes++; return NoAnswer(); }, default);
        await cache.GetAsync(refresh: false, _ => { probes++; return NoAnswer(); }, default);

        probes.Should().Be(2);
    }

    [Fact]
    public async Task A_held_answer_reports_when_it_was_probed_rather_than_when_it_was_read()
    {
        var cache = new MediaPlaneHardwareProbeCache(
            new MemoryCache(new MemoryCacheOptions()), ClockAt(Probed, LaterOn), Env);

        var first = await cache.GetAsync(refresh: false, _ => Answered(), default);
        var second = await cache.GetAsync(refresh: false, _ => Answered(), default);

        first.ProbedAtUtc.Should().Be(Probed);
        second.ProbedAtUtc.Should().Be(Probed);
    }

    [Fact]
    public async Task A_refresh_the_remux_does_not_answer_keeps_the_reading_it_had()
    {
        var cache = new MediaPlaneHardwareProbeCache(
            new MemoryCache(new MemoryCacheOptions()), ClockAt(Probed, LaterOn), Env);
        await cache.GetAsync(refresh: false, _ => Answered(), default);

        var afterFailure = await cache.GetAsync(refresh: true, _ => NoAnswer(), default);

        afterFailure.Entries.Should().BeEquivalentTo(SomeEntries);
        afterFailure.ProbedAtUtc.Should().Be(Probed);
    }

    [Fact]
    public async Task A_failed_refresh_leaves_the_next_read_nothing_to_probe_for()
    {
        var probes = 0;
        var cache = new MediaPlaneHardwareProbeCache(
            new MemoryCache(new MemoryCacheOptions()), ClockAt(Probed, LaterOn), Env);
        await cache.GetAsync(refresh: false, _ => Answered(), default);
        await cache.GetAsync(refresh: true, _ => NoAnswer(), default);

        var next = await cache.GetAsync(refresh: false, _ => { probes++; return NoAnswer(); }, default);

        probes.Should().Be(0);
        next.Entries.Should().BeEquivalentTo(SomeEntries);
    }
}
