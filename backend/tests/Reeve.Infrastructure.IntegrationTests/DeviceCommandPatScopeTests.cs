using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class DeviceCommandPatScopeTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SendCanonicalCommandAsync_view_only_PAT_cannot_actuate_even_though_role_grants_control()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_view_only_PAT_cannot_actuate_even_though_role_grants_control));
        var (service, plugin, accessor, user, deviceId) = Arrange(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, PermissionCodes.DevicesView));

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "unlocked") });

        var act = () => service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await act.Should().ThrowAsync<DeviceAccessDeniedException>(
            "a devices.view-scoped PAT must not be able to send a canonical command even when the user's role grants devices.control");
        plugin.ReceivedCommands.Should().BeEmpty("the denied command must never reach the plugin");
    }

    [Fact]
    public async Task SetRawPropertiesAsync_view_only_PAT_cannot_actuate()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetRawPropertiesAsync_view_only_PAT_cannot_actuate));
        var (service, plugin, accessor, user, deviceId) = Arrange(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, PermissionCodes.DevicesView));

        var properties = new Dictionary<string, JsonElement>
        {
            ["lock.lockState"] = JsonSerializer.SerializeToElement("unlocked"),
        };

        var act = () => service.SetRawPropertiesAsync(user.Id, deviceId, properties);

        await act.Should().ThrowAsync<DeviceAccessDeniedException>(
            "the raw-property write path must honour the PAT scope exactly like the canonical path");
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_PAT_limited_to_another_device_cannot_command_a_source(bool fromValues)
    {
        using var dbContext = TestDbContextFactory.Create($"{nameof(A_PAT_limited_to_another_device_cannot_command_a_source)}_{fromValues}");
        var (service, plugin, accessor, user, deviceId) = Arrange(dbContext);
        var sourceId = dbContext.DeviceSources.Single().Id;
        var principal = BuildPatPrincipal(user.Id, PermissionCodes.DevicesView, PermissionCodes.DevicesControl);
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(PatScopeClaims.ScopeJsonClaim, PatScopeJson.Serialize(new PatScope(
            PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = [Guid.NewGuid()] }))));
        accessor.Principal.Returns(principal);

        Func<Task> act = fromValues
            ? () => service.SendCanonicalCommandFromValuesToSourceAsync(user.Id, sourceId,
                new Dictionary<string, JsonElement> { ["lock.lockState"] = JsonSerializer.SerializeToElement("unlocked") })
            : () => service.SendCanonicalCommandToSourceAsync(user.Id, sourceId, new CanonicalDeviceCommandRequest(
                DeviceType.Lock, new[] { DeviceCommandValue.Enum("lock.lockState", "unlocked") }));

        await act.Should().ThrowAsync<DeviceAccessDeniedException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_view_and_control_PAT_dispatches()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_view_and_control_PAT_dispatches));
        var (service, plugin, accessor, user, deviceId) = Arrange(dbContext);
        accessor.Principal.Returns(BuildPatPrincipal(user.Id, PermissionCodes.DevicesView, PermissionCodes.DevicesControl));

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });

        var response = await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        plugin.ReceivedCommands.Should().ContainSingle("a PAT scoped to include devices.control must NOT be over-restricted");
        response.Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_cookie_session_dispatches_with_full_role_permissions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_cookie_session_dispatches_with_full_role_permissions));
        var (service, plugin, accessor, user, deviceId) = Arrange(dbContext);
        accessor.Principal.Returns((ClaimsPrincipal?)null);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });

        await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        plugin.ReceivedCommands.Should().ContainSingle("session-cookie auth must keep its full role permissions");
    }

    [Fact]
    public async Task Scope_limited_PAT_still_sees_ViewOnly_override_device_but_not_a_plain_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Scope_limited_PAT_still_sees_ViewOnly_override_device_but_not_a_plain_device));
        var (service, _, accessor, user, overrideDeviceId) = Arrange(dbContext);

        var plainDeviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, plainDeviceId, "0x00124b0022plain", "Hallway Light", "Light", null, DeviceAvailability.Online, Now);
        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(user.Id, overrideDeviceId, DeviceAccessOverrideMode.ViewOnly, Now));
        dbContext.SaveChanges();

        accessor.Principal.Returns(BuildPatPrincipal(user.Id));

        var detail = await service.GetTypedDeviceAsync(user.Id, overrideDeviceId);
        detail.Should().NotBeNull("a ViewOnly per-device override must still grant view after the base scope is narrowed (overrides preserved)");

        var act = () => service.GetTypedDeviceAsync(user.Id, plainDeviceId);
        await act.Should().ThrowAsync<DeviceNotFoundException>(
            "with an empty PAT scope and no override, the base view permission must be narrowed away (this is the bug-distinguishing assertion)");
    }

    [Fact]
    public async Task Cached_full_session_context_is_not_reused_for_a_scoped_PAT()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Cached_full_session_context_is_not_reused_for_a_scoped_PAT));
        var (service, plugin, accessor, user, deviceId) = Arrange(dbContext);

        accessor.Principal.Returns((ClaimsPrincipal?)null);
        var locked = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });
        await service.SendCanonicalCommandAsync(user.Id, deviceId, locked);
        plugin.ReceivedCommands.Should().ContainSingle("the full session retains control");

        accessor.Principal.Returns(BuildPatPrincipal(user.Id, PermissionCodes.DevicesView));
        var unlock = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "unlocked") });
        var act = () => service.SendCanonicalCommandAsync(user.Id, deviceId, unlock);

        await act.Should().ThrowAsync<DeviceAccessDeniedException>("the scoped PAT must not inherit the session's cached control grant");
        plugin.ReceivedCommands.Should().ContainSingle("the view-only PAT command must never reach the plugin (still only the first session command)");
    }

    private static (DeviceService Service, RecordingInputPlugin Plugin, ICurrentUserAccessor Accessor, User User, Guid DeviceId) Arrange(
        ReeveDbContext dbContext)
    {
        var clock = new TestClock(Now);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var manager = Substitute.For<IPluginInstanceManager>();
        var plugin = new RecordingInputPlugin(supportsTypedCommands: true);
        var accessor = Substitute.For<ICurrentUserAccessor>();

        var user = CreateHouseholdMember(dbContext, Now);
        accessor.UserId.Returns(user.Id);

        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0x00124b0022aa55bb",
            "Front Door Lock",
            "Lock",
            null,
            DeviceAvailability.Online,
            Now,
            pluginInstanceId: instanceId);

        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Lock,
            new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) });
        var activeSourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
        var descriptorDoc = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(activeSourceId, null, Now, Now, typedStateJson: null, capabilityDescriptorJson: descriptorDoc));
        dbContext.SaveChanges();

        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");

        var authorizationService = new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), clock, currentUserAccessor: accessor,
            patScopeFilter: new PatScopeFilter(dbContext, auditWriter));

        var service = new DeviceService(
            dbContext,
            clock,
            manager,
            notifier,
            TestDomainMetrics.Create(),
            TestCommandLogs.For(dbContext),
            authorizationService: authorizationService,
            currentUserAccessor: accessor,
            accessContexts: TestAccessContexts.Create(dbContext, authorizationService, accessor),
            ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), liveStates: new FakeLiveDeviceStates(), pluginConfig: PluginViews.Over(dbContext));

        return (service, plugin, accessor, user, deviceId);
    }

    private static User CreateHouseholdMember(ReeveDbContext dbContext, DateTimeOffset assignedAtUtc)
    {
        var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, assignedAtUtc));
        dbContext.SaveChanges();
        return user;
    }

    private static ClaimsPrincipal BuildPatPrincipal(Guid userId, params string[] permissionCodes)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            new(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()),
        };
        foreach (var code in permissionCodes)
        {
            claims.Add(new Claim(AuthenticationConstants.PermissionsClaim, code));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, PatAuthenticationDefaults.SchemeName));
    }

    private sealed class RecordingInputPlugin(bool supportsTypedCommands) : IInputPlugin
    {
        public List<(string SourceId, DeviceCommand Command)> ReceivedCommands { get; } = [];

        public bool SupportsTypedCommands => supportsTypedCommands;

        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            ReceivedCommands.Add((deviceSourceId, command));
            return Task.CompletedTask;
        }

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The canonical command path must not route through the raw command overload.");

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
