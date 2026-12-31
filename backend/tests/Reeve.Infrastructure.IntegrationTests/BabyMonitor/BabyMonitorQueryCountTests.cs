using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.BabyMonitor;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorQueryCountTests : IBabyMonitorMessageSender, IBabyMonitorRoomStore
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 22, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_minute_of_listening_counts_its_queries()
    {
        var name = $"baby_monitor_count_{Guid.NewGuid():N}";
        await using var seed = await TestDbContextFactory.CreateAsync(name);
        var member = Guid.NewGuid();
        seed.SeedUser(member);
        var camera = LogicalDeviceTestBuilder.AddLogicalDevice(seed, Guid.NewGuid(), "cam", "Nursery camera", "Camera", null, DeviceAvailability.Online, Now).Id;
        var profile = new BabyMonitorProfile(Guid.NewGuid(), member, Now);
        profile.Configure(new BabyMonitorProfileSettings("Nursery", camera, ["crying"], BabyMonitorSoundSensitivity.Medium, null, false, 30, 5, null), Now);
        profile.SetMembers([member]);
        seed.BabyMonitorProfiles.Add(profile);
        await seed.SaveChangesAsync();
        var counter = new CommandCounter();
        await using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(name)).UseTimescaleDb().AddInterceptors(counter).Options);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var access = new BabyMonitorUseAccess(db, TestAccessContexts.CreateOverStateLoadedNow(db, Substitute.For<IAuthorizationService>(), Substitute.For<ICurrentUserAccessor>()), clock);
        var reader = new CountingReader(new BabyMonitorCameraReader(ScopeFactoryForTests.Handing(db)), counter);
        var time = new FakeTimeProvider(Now);
        var snapshot = new BabyMonitorProfileSnapshot(
            profile.Id, "Nursery", camera, new Dictionary<Guid, string> { [member] = "Alex" }, BabyMonitorRules.From(profile) with { CameraDeviceId = camera });
        var rooms = new BabyMonitorRooms(
            new FakeConfigView<BabyMonitorHousehold>(new BabyMonitorHousehold([snapshot])), reader, Substitute.For<ICameraMotionReader>(),
            Substitute.For<IBabyMonitorPictureProbe>(), this, Options.Create(new BabyMonitorOptions { Enabled = true }), time, Now, NullLogger<BabyMonitorRoom>.Instance);
        var room = rooms.Open(profile.Id, null, this);
        var session = room.StartSession(member, "phone").SessionId;
        var accessQueries = 0;

        for (var second = 0; second < 60; second++)
        {
            if (second % 30 == 0)
            {
                var before = counter.Total;
                (await access.CheckAsync(member, profile.Id, CancellationToken.None)).Verdict.Should().Be(BabyMonitorUseVerdict.Allowed);
                accessQueries += counter.Total - before;
                room.Heartbeat(session, member).Should().NotBeNull();
            }

            room.Tick();
            await room.Settled;
            time.Advance(TimeSpan.FromSeconds(1));
        }

        reader.Reads.Should().Be(12);
        accessQueries.Should().Be(6);
        reader.Queries.Should().Be(24);
    }

    Task IBabyMonitorMessageSender.SendAsync(Guid userId, BabyMonitorMessage message, CancellationToken cancellationToken) => Task.CompletedTask;

    Task IBabyMonitorRoomStore.SaveAsync(BabyMonitorSavedRoom room) => Task.CompletedTask;

    Task IBabyMonitorRoomStore.ClearAsync() => Task.CompletedTask;

    private sealed class CountingReader(IBabyMonitorCameraReader reader, CommandCounter counter) : IBabyMonitorCameraReader
    {
        public int Reads { get; private set; }

        public int Queries { get; private set; }

        public async Task<BabyMonitorCameraReading> ReadAsync(Guid cameraId, CancellationToken ct)
        {
            var before = counter.Total;
            var reading = await reader.ReadAsync(cameraId, ct);
            Queries += counter.Total - before;
            Reads++;
            return reading;
        }
    }
}
