using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Devices;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class UtilityDeviceAccessFilterTests : IDisposable
{
    private readonly ReeveDbContext _dbContext;
    private readonly FakeTimeProvider _time = new();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _deviceId = Guid.NewGuid();

    public UtilityDeviceAccessFilterTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _dbContext = new ReeveDbContext(options);

        var source = new DeviceSource(Guid.NewGuid(), $"ext-{_deviceId:N}", "Sensor", null, DateTimeOffset.UnixEpoch);
        _dbContext.LogicalDevices.Add(new LogicalDevice(_deviceId, "Sensor", "Meter Source", null, source, DateTimeOffset.UnixEpoch));
        SeedViewAccess();
        _dbContext.SaveChanges();
    }

    public void Dispose() => _dbContext.Dispose();

    private void SeedViewAccess()
    {
        var permissionId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        _dbContext.Permissions.Add(new Permission(permissionId, PermissionCodes.DevicesView, "Devices view", "View devices", true));
        _dbContext.Roles.Add(new Role(roleId, "Viewer", "Viewer role", false));
        _dbContext.RolePermissions.Add(new RolePermission(roleId, permissionId));
        _dbContext.Users.Add(new User(_userId, $"u{_userId:N}", "User", null, UserStatus.Active, false));
        _dbContext.UserRoles.Add(new UserRole(_userId, roleId, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public async Task A_device_hidden_after_priming_is_filtered_on_the_next_state_read()
    {
        var filter = new UtilityDeviceAccessFilter(TestAccessContexts.Create(
            _dbContext, Substitute.For<IAuthorizationService>(), _time,
            new AuthorizationCacheOptions { AccessContextTtl = TimeSpan.FromSeconds(3) }));

        (await filter.FilterAccessibleDeviceIdsAsync(_userId, new[] { _deviceId }, CancellationToken.None))
            .Should().Contain(_deviceId);

        _dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(
            _userId, _deviceId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UnixEpoch));
        await _dbContext.SaveChangesAsync();

        (await filter.FilterAccessibleDeviceIdsAsync(_userId, new[] { _deviceId }, CancellationToken.None))
            .Should().BeEmpty();
    }
}
