using System.Linq.Expressions;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.BabyMonitor;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorProfileServiceFindingCountTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private readonly Guid _manager = Guid.NewGuid(), _camera = Guid.NewGuid(), _other = Guid.NewGuid();
    private readonly ReeveDbContext _db;
    private readonly IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();
    private readonly IDeviceModelFindingQuery _findings = Substitute.For<IDeviceModelFindingQuery>();
    private readonly BabyMonitorProfileService _service;

    public BabyMonitorProfileServiceFindingCountTests()
    {
        _db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        foreach (var id in new[] { _camera, _other })
            _db.LogicalDevices.Add(new LogicalDevice(id, DeviceTypes.Camera, "Camera", null, new DeviceSource(Guid.NewGuid(), $"cam-{id}", DeviceTypes.Camera, null, Now), Now));
        _db.SaveChanges();

        _authorization.GetEffectiveDeviceAccessAsync(_manager, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => new EffectiveDeviceAccessResponse((Guid)call[1], true, true, "test", null));
        _authorization.GetAccessibleDevicesFilterAsync(_manager, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<LogicalDevice, bool>>>(device => true));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        _service = new BabyMonitorProfileService(_db, _authorization, NoPrincipal(), clock, Substitute.For<IObjectFindings>(), _findings,
            Options.Create(new BabyMonitorOptions { Enabled = true }), new FakeBabyMonitorCluster(), NullLogger<BabyMonitorProfileService>.Instance);
    }

    private static ICurrentUserAccessor NoPrincipal()
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        return accessor;
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task The_profile_list_reports_the_open_error_findings_of_each_profile()
    {
        var replaced = (await _service.CreateAsync(_manager, Request("Nursery", _camera), CancellationToken.None)).Id;
        var healthy = (await _service.CreateAsync(_manager, Request("Guest room", _other), CancellationToken.None)).Id;
        _findings.CountOpenErrorsByObjectAsync(BabyMonitorProfileReferenceSource.ReferenceObjectType,
                Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, int> { [replaced] = 1 });

        var profiles = await _service.ListAsync(_manager, CancellationToken.None);

        profiles.Single(profile => profile.Id == replaced).ModelFindingCount.Should().Be(1);
        profiles.Single(profile => profile.Id == healthy).ModelFindingCount.Should().Be(0);
    }

    [Fact]
    public async Task The_finding_count_is_zero_for_a_manager_who_cannot_see_the_camera()
    {
        var profile = (await _service.CreateAsync(_manager, Request("Nursery", _camera), CancellationToken.None)).Id;
        _findings.CountOpenErrorsByObjectAsync(BabyMonitorProfileReferenceSource.ReferenceObjectType,
                Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, int> { [profile] = 1 });
        _authorization.GetAccessibleDevicesFilterAsync(_manager, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Expression<Func<LogicalDevice, bool>>>(device => device.Id != _camera));

        var listed = (await _service.ListAsync(_manager, CancellationToken.None)).Single();

        listed.CameraName.Should().BeNull();
        listed.ModelFindingCount.Should().Be(0);
    }

    [Fact]
    public async Task Candidates_and_sound_classes_refuse_a_retired_camera_and_serve_a_live_one()
    {
        RetireCamera(_camera);

        var candidates = () => _service.GetCandidatesAsync(_manager, _camera, CancellationToken.None);
        var soundClasses = () => _service.GetObservedSoundClassesAsync(_manager, _camera, CancellationToken.None);

        await candidates.Should().ThrowAsync<BabyMonitorCameraInvalidException>();
        await soundClasses.Should().ThrowAsync<BabyMonitorCameraInvalidException>();
        await _service.Invoking(service => service.GetObservedSoundClassesAsync(_manager, _other, CancellationToken.None))
            .Should().NotThrowAsync();
    }

    private void RetireCamera(Guid camera)
    {
        var device = _db.LogicalDevices.Include(entity => entity.Sources).Single(entity => entity.Id == camera);
        _db.LogicalDevices.Add(LogicalDevice.RehomeSource(device, device.Sources.Single().Id, "Sensor", null, Guid.NewGuid(), Now.AddSeconds(1)).Target);
        _db.SaveChanges();
    }

    private static BabyMonitorProfileRequest Request(string name, Guid camera) => new(name, camera, ["crying"], "medium", null, false, 20, 3, null, []);
}
