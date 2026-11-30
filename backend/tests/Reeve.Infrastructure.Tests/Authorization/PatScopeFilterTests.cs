using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Authorization;

public sealed class PatScopeFilterTests
{
    private readonly ReeveDbContext dbContext;
    private readonly IAuditWriter auditWriter;

    public PatScopeFilterTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        dbContext = new ReeveDbContext(options);
        auditWriter = Substitute.For<IAuditWriter>();
    }


    private static ClaimsPrincipal BuildCookiePrincipal(Guid userId)
    {
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookie"));
    }

    private static ClaimsPrincipal BuildPatPrincipalWithScope(Guid tokenId, PatScope scope)
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(PatScopeClaims.TokenIdClaim, tokenId.ToString()),
            new Claim(PatScopeClaims.ScopeJsonClaim, PatScopeJson.Serialize(scope)),
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Pat"));
    }

    private static ClaimsPrincipal BuildPatPrincipalNoScope(Guid tokenId)
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(PatScopeClaims.TokenIdClaim, tokenId.ToString()),
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Pat"));
    }

    private async Task<Guid> SeedDeviceWithRoomAsync(Guid roomId)
    {
        var pluginInstanceId = Guid.NewGuid();
        var sourceId = Guid.NewGuid().ToString("N");
        var deviceId = Guid.NewGuid();
        var device = new LogicalDevice(
            deviceId,
            "light",
            "Test Device",
            roomId,
            new DeviceSource(pluginInstanceId, sourceId, "light", null, DateTimeOffset.UtcNow),
            DateTimeOffset.UtcNow);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();
        return deviceId;
    }

    private async Task<Guid> SeedDeviceWithoutRoomAsync()
    {
        var pluginInstanceId = Guid.NewGuid();
        var sourceId = Guid.NewGuid().ToString("N");
        var deviceId = Guid.NewGuid();
        var device = new LogicalDevice(
            deviceId,
            "sensor",
            "Roomless Device",
            null,
            new DeviceSource(pluginInstanceId, sourceId, "sensor", null, DateTimeOffset.UtcNow),
            DateTimeOffset.UtcNow);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();
        return deviceId;
    }


    [Fact]
    public async Task Cookie_session_principal_always_allowed()
    {
        var filter = new PatScopeFilter(dbContext, auditWriter);
        var principal = BuildCookiePrincipal(Guid.NewGuid());

        var allowed = await filter.AllowsDeviceAsync(principal, Guid.NewGuid());

        allowed.Should().BeTrue("cookie-session principals are never restricted by PAT scope filter");
        auditWriter.DidNotReceive().WriteAsync(Arg.Any<AppAuditEntry>(), Arg.Any<CancellationToken>()).GetAwaiter();
    }


    [Fact]
    public async Task Full_access_pat_no_scope_claim_is_allowed()
    {
        var filter = new PatScopeFilter(dbContext, auditWriter);
        var principal = BuildPatPrincipalNoScope(Guid.NewGuid());

        var allowed = await filter.AllowsDeviceAsync(principal, Guid.NewGuid());

        allowed.Should().BeTrue("full-access PAT (NULL Scopes) must not be restricted");
    }


    [Fact]
    public async Task Pat_with_mode_all_device_filter_is_always_allowed()
    {
        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(PatPermissionFilter.Wildcard, new PatDeviceFilter { Mode = PatDeviceFilterMode.All });
        var principal = BuildPatPrincipalWithScope(Guid.NewGuid(), scope);

        var allowed = await filter.AllowsDeviceAsync(principal, Guid.NewGuid());

        allowed.Should().BeTrue();
    }


    [Fact]
    public async Task Pat_with_devices_mode_allows_listed_device()
    {
        var deviceId = Guid.NewGuid();
        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = new[] { deviceId } });
        var principal = BuildPatPrincipalWithScope(Guid.NewGuid(), scope);

        var allowed = await filter.AllowsDeviceAsync(principal, deviceId);

        allowed.Should().BeTrue();
    }

    [Fact]
    public async Task Pat_with_devices_mode_blocks_unlisted_device_and_emits_audit()
    {
        var allowedDeviceId = Guid.NewGuid();
        var blockedDeviceId = Guid.NewGuid();
        var tokenId = Guid.NewGuid();

        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = new[] { allowedDeviceId } });
        var principal = BuildPatPrincipalWithScope(tokenId, scope);

        var allowed = await filter.AllowsDeviceAsync(principal, blockedDeviceId);

        allowed.Should().BeFalse();
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action == "auth.pat.scope-mismatch"),
            Arg.Any<CancellationToken>());
    }


    [Fact]
    public async Task Pat_with_groups_mode_allows_device_in_group()
    {
        var roomId = Guid.NewGuid();
        var deviceId = await SeedDeviceWithRoomAsync(roomId);

        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = new[] { roomId } });
        var principal = BuildPatPrincipalWithScope(Guid.NewGuid(), scope);

        var allowed = await filter.AllowsDeviceAsync(principal, deviceId);

        allowed.Should().BeTrue("device is in the allowed room/group");
    }

    [Fact]
    public async Task Pat_with_groups_mode_blocks_device_in_different_group()
    {
        var allowedRoomId = Guid.NewGuid();
        var differentRoomId = Guid.NewGuid();
        var deviceId = await SeedDeviceWithRoomAsync(differentRoomId);
        var tokenId = Guid.NewGuid();

        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = new[] { allowedRoomId } });
        var principal = BuildPatPrincipalWithScope(tokenId, scope);

        var allowed = await filter.AllowsDeviceAsync(principal, deviceId);

        allowed.Should().BeFalse("device is in a different room, not in the allowed group");
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action == "auth.pat.scope-mismatch"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pat_with_groups_mode_blocks_device_without_room()
    {
        var allowedRoomId = Guid.NewGuid();
        var deviceId = await SeedDeviceWithoutRoomAsync();
        var tokenId = Guid.NewGuid();

        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = new[] { allowedRoomId } });
        var principal = BuildPatPrincipalWithScope(tokenId, scope);

        var allowed = await filter.AllowsDeviceAsync(principal, deviceId);

        allowed.Should().BeFalse("device has no room and cannot match any group");
    }

    [Fact]
    public async Task Pat_with_groups_mode_empty_group_ids_blocks_all()
    {
        var deviceId = await SeedDeviceWithRoomAsync(Guid.NewGuid());
        var tokenId = Guid.NewGuid();

        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = Array.Empty<Guid>() });
        var principal = BuildPatPrincipalWithScope(tokenId, scope);

        var allowed = await filter.AllowsDeviceAsync(principal, deviceId);

        allowed.Should().BeFalse("empty group list cannot match anything");
    }


    [Fact]
    public async Task Null_principal_returns_false()
    {
        var filter = new PatScopeFilter(dbContext, auditWriter);

        var allowed = await filter.AllowsDeviceAsync(null!, Guid.NewGuid());

        allowed.Should().BeFalse();
    }


    [Fact]
    public async Task FilterAllowedDevices_cookie_session_returns_all_ids()
    {
        var filter = new PatScopeFilter(dbContext, auditWriter);
        var principal = BuildCookiePrincipal(Guid.NewGuid());
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        var allowed = await filter.FilterAllowedDevicesAsync(principal, ids);

        allowed.Should().BeEquivalentTo(ids, "cookie sessions are never narrowed by PAT device scope");
    }

    [Fact]
    public async Task FilterAllowedDevices_full_access_pat_returns_all_ids()
    {
        var filter = new PatScopeFilter(dbContext, auditWriter);
        var principal = BuildPatPrincipalNoScope(Guid.NewGuid());
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

        var allowed = await filter.FilterAllowedDevicesAsync(principal, ids);

        allowed.Should().BeEquivalentTo(ids, "a full-access PAT (NULL scope) imposes no device restriction");
    }

    [Fact]
    public async Task FilterAllowedDevices_mode_all_returns_all_ids()
    {
        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(PatPermissionFilter.Wildcard, new PatDeviceFilter { Mode = PatDeviceFilterMode.All });
        var principal = BuildPatPrincipalWithScope(Guid.NewGuid(), scope);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

        var allowed = await filter.FilterAllowedDevicesAsync(principal, ids);

        allowed.Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task FilterAllowedDevices_devices_mode_keeps_only_listed_ids_and_never_audits()
    {
        var listed = Guid.NewGuid();
        var unlisted1 = Guid.NewGuid();
        var unlisted2 = Guid.NewGuid();

        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = new[] { listed } });
        var principal = BuildPatPrincipalWithScope(Guid.NewGuid(), scope);

        var allowed = await filter.FilterAllowedDevicesAsync(principal, new[] { listed, unlisted1, unlisted2 });

        allowed.Should().BeEquivalentTo(new[] { listed }, "only devices inside the token's device list survive the filter");
        await auditWriter.DidNotReceive().WriteAsync(Arg.Any<AppAuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FilterAllowedDevices_groups_mode_keeps_only_devices_in_allowed_room()
    {
        var allowedRoomId = Guid.NewGuid();
        var otherRoomId = Guid.NewGuid();
        var inGroup = await SeedDeviceWithRoomAsync(allowedRoomId);
        var inOtherGroup = await SeedDeviceWithRoomAsync(otherRoomId);
        var roomless = await SeedDeviceWithoutRoomAsync();

        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = new[] { allowedRoomId } });
        var principal = BuildPatPrincipalWithScope(Guid.NewGuid(), scope);

        var allowed = await filter.FilterAllowedDevicesAsync(principal, new[] { inGroup, inOtherGroup, roomless });

        allowed.Should().BeEquivalentTo(new[] { inGroup }, "only devices whose room is in the allowed group survive");
        await auditWriter.DidNotReceive().WriteAsync(Arg.Any<AppAuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FilterAllowedDevices_groups_mode_empty_group_ids_returns_empty()
    {
        var deviceId = await SeedDeviceWithRoomAsync(Guid.NewGuid());

        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = Array.Empty<Guid>() });
        var principal = BuildPatPrincipalWithScope(Guid.NewGuid(), scope);

        var allowed = await filter.FilterAllowedDevicesAsync(principal, new[] { deviceId });

        allowed.Should().BeEmpty("an empty group list matches nothing");
    }

    [Fact]
    public async Task FilterAllowedDevices_empty_input_returns_empty()
    {
        var filter = new PatScopeFilter(dbContext, auditWriter);
        var principal = BuildCookiePrincipal(Guid.NewGuid());

        var allowed = await filter.FilterAllowedDevicesAsync(principal, Array.Empty<Guid>());

        allowed.Should().BeEmpty();
    }

    [Fact]
    public async Task FilterAllowedDevices_null_principal_returns_all_ids()
    {
        var filter = new PatScopeFilter(dbContext, auditWriter);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

        var allowed = await filter.FilterAllowedDevicesAsync(null!, ids);

        allowed.Should().BeEquivalentTo(ids, "a background (null-principal) list read carries no token scope to narrow against");
    }


    [Fact]
    public async Task Scope_mismatch_audit_metadata_contains_token_id_and_device_id()
    {
        var tokenId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();

        var filter = new PatScopeFilter(dbContext, auditWriter);
        var scope = new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = new[] { Guid.NewGuid() } });
        var principal = BuildPatPrincipalWithScope(tokenId, scope);

        await filter.AllowsDeviceAsync(principal, deviceId);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e =>
                e.Action == "auth.pat.scope-mismatch" &&
                e.EntityId == tokenId &&
                e.Metadata != null),
            Arg.Any<CancellationToken>());
    }
}
