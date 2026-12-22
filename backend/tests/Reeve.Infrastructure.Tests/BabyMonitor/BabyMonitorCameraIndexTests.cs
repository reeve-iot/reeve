using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorCameraIndexTests
{
    [Fact]
    public async Task Only_enabled_profiles_with_a_camera_and_sound_classes_are_indexed()
    {
        var camera = Guid.NewGuid();
        var profiles = new[]
        {
            Profile(camera, new HashSet<string>([" Crying "])),
            Profile(null, new HashSet<string>(["crying"])),
            Profile(camera, new HashSet<string>()),
        };
        var disabled = Create(new CountingProfileSource(new(false, profiles)), new FakeTimeProvider());
        (await disabled.GetAsync(default)).ByCamera.Should().BeEmpty();

        var enabled = Create(new CountingProfileSource(new(true, profiles)), new FakeTimeProvider());
        var targets = await enabled.GetAsync(default);
        targets.ProfilesFor(camera, "crying").Should().ContainSingle().Which.Should().Be(profiles[0].Id);
        targets.ProfilesFor(camera, "CRYING").Should().ContainSingle();
    }

    [Fact]
    public async Task Refresh_after_ttl_finds_a_profile_added_since_the_last_load()
    {
        var time = new FakeTimeProvider();
        var source = new CountingProfileSource(new(true, []));
        var index = Create(source, time);
        var camera = Guid.NewGuid();
        var profile = Profile(camera, new HashSet<string>([" Crying "]));

        (await index.GetAsync(default)).ProfilesFor(camera, "crying").Should().BeEmpty();
        (await index.GetAsync(default)).ProfilesFor(camera, "crying").Should().BeEmpty();
        source.Calls.Should().Be(1);

        source.Household = new(true, [profile]);
        time.Advance(TimeSpan.FromSeconds(2));
        (await index.GetAsync(default)).ProfilesFor(camera, "CRYING").Should().ContainSingle().Which.Should().Be(profile.Id);
        source.Calls.Should().Be(2);
    }

    [Fact]
    public async Task Failed_refresh_keeps_the_last_good_targets()
    {
        var time = new FakeTimeProvider();
        var camera = Guid.NewGuid();
        var profile = Profile(camera, new HashSet<string>(["crying"]));
        var source = new CountingProfileSource(new(true, [profile]));
        var index = Create(source, time);

        (await index.GetAsync(default)).ProfilesFor(camera, "crying").Should().Contain(profile.Id);
        source.Failure = new InvalidOperationException("source unavailable");
        time.Advance(TimeSpan.FromSeconds(2));

        (await index.GetAsync(default)).ProfilesFor(camera, "crying").Should().ContainSingle().Which.Should().Be(profile.Id);
        source.Calls.Should().Be(2);
        (await index.GetAsync(default)).ProfilesFor(camera, "crying").Should().ContainSingle().Which.Should().Be(profile.Id);
        source.Calls.Should().Be(2);

        var otherCamera = Guid.NewGuid();
        var other = Profile(otherCamera, new HashSet<string>(["crying"]));
        source.Failure = null;
        source.Household = new(true, [profile, other]);
        time.Advance(TimeSpan.FromMilliseconds(500));
        (await index.GetAsync(default)).ProfilesFor(otherCamera, "crying").Should().BeEmpty();
        source.Calls.Should().Be(2);

        time.Advance(TimeSpan.FromMilliseconds(500));
        (await index.GetAsync(default)).ProfilesFor(otherCamera, "crying").Should().ContainSingle().Which.Should().Be(other.Id);
        source.Calls.Should().Be(3);
    }

    [Fact]
    public async Task Failed_first_load_is_cached_for_the_refresh_period()
    {
        var time = new FakeTimeProvider();
        var source = new CountingProfileSource(new(true, [])) { Failure = new InvalidOperationException("source unavailable") };
        var index = Create(source, time);

        (await index.GetAsync(default)).ByCamera.Should().BeEmpty();
        (await index.GetAsync(default)).ByCamera.Should().BeEmpty();
        source.Calls.Should().Be(1);

        var camera = Guid.NewGuid();
        var profile = Profile(camera, new HashSet<string>(["crying"]));
        source.Failure = null;
        source.Household = new(true, [profile]);
        time.Advance(TimeSpan.FromMilliseconds(500));
        (await index.GetAsync(default)).ByCamera.Should().BeEmpty();
        source.Calls.Should().Be(1);

        time.Advance(TimeSpan.FromMilliseconds(500));
        (await index.GetAsync(default)).ProfilesFor(camera, "crying").Should().ContainSingle().Which.Should().Be(profile.Id);
        source.Calls.Should().Be(2);
    }

    private static BabyMonitorCameraIndex Create(CountingProfileSource source, TimeProvider time)
    {
        var options = Options.Create(new BabyMonitorOptions { CameraIndexRefreshSeconds = 1 });
        return new(source, options, NullLogger<BabyMonitorCameraIndex>.Instance, time);
    }

    private static BabyMonitorProfileSnapshot Profile(Guid? camera, IReadOnlySet<string> classes)
    {
        var id = Guid.NewGuid();
        return new(id, "Nursery", camera, new Dictionary<Guid, string>(),
            new BabyMonitorRules(id, 1, camera, new HashSet<string>(classes), 2, TimeSpan.FromSeconds(10), .6,
                false, TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(3), null));
    }

    private sealed class CountingProfileSource(BabyMonitorHousehold household) : IBabyMonitorProfileSource
    {
        public Task<BabyMonitorProfileSnapshot?> LoadAsync(Guid profileId, CancellationToken ct) => throw new NotSupportedException();

        public BabyMonitorHousehold Household { get; set; } = household;
        public Exception? Failure { get; set; }
        public int Calls { get; private set; }

        public Task<BabyMonitorHousehold> LoadAsync(CancellationToken ct)
        {
            Calls++;
            return Failure is null ? Task.FromResult(Household) : Task.FromException<BabyMonitorHousehold>(Failure);
        }
    }
}
