using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Contracts.Devices;
using Reeve.Tests.Shared;

using ContractFailoverPolicy = Reeve.Contracts.Devices.FailoverPolicy;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;
using ContractDeviceCapabilityDto = Reeve.Contracts.Devices.DeviceCapabilityDto;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class LogicalDeviceServiceRbacTests
{
    private readonly DateTimeOffset _now = new(2026, 4, 26, 20, 0, 0, TimeSpan.Zero);
    private readonly TestClock _clock;
    private readonly ICurrentUserAccessor _currentUserAccessor = Substitute.For<ICurrentUserAccessor>();
    private readonly IAuthorizationService _authorizationService = Substitute.For<IAuthorizationService>();
    private readonly Guid _userId = Guid.NewGuid();

    public LogicalDeviceServiceRbacTests()
    {
        _clock = new TestClock(_now);
        _currentUserAccessor.UserId.Returns(_userId);
        _currentUserAccessor.Principal.Returns((ClaimsPrincipal?)null);
        _authorizationService.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(System.Array.Empty<string>()));
    }

    private void GrantManagePermission()
    {
        _authorizationService.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[]
            {
                PermissionCodes.DevicesView, PermissionCodes.DevicesControl, PermissionCodes.DevicesManage,
            }));
    }

    private void SeedCurrentUser(ReeveDbContext db)
    {
        db.SeedUser(_userId);
    }

    private LogicalDeviceService CreateService(ReeveDbContext dbContext)
    {
        return new LogicalDeviceService(
            dbContext,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            _clock,
            new NoOpLogicalDeviceRealtimeNotifier(),
            NullLogger<LogicalDeviceService>.Instance,
            _currentUserAccessor,
            _authorizationService,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(dbContext), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>());
    }

    [Fact]
    public async Task GetByIdAsync_user_without_view_throws_NotFound()
    {
        var deviceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(GetByIdAsync_user_without_view_throws_NotFound));
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Bulb", null, CreateSource("s1"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, false, false, "RolePermissions", null));

        var service = CreateService(dbContext);

        var act = () => service.GetByIdAsync(deviceId);

        await act.Should().ThrowAsync<LogicalDeviceNotFoundException>();
    }

    [Fact]
    public async Task GetByIdAsync_user_with_HiddenOverride_throws_NotFound()
    {
        var deviceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(GetByIdAsync_user_with_HiddenOverride_throws_NotFound));
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Bulb", null, CreateSource("s1"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, false, false, "HiddenOverride", "Hidden"));

        var service = CreateService(dbContext);

        var act = () => service.GetByIdAsync(deviceId);

        await act.Should().ThrowAsync<LogicalDeviceNotFoundException>();
    }

    [Fact]
    public async Task GetByIdAsync_user_with_ViewOnlyOverride_succeeds()
    {
        var deviceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(GetByIdAsync_user_with_ViewOnlyOverride_succeeds));
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Bulb", null, CreateSource("s1"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, true, false, "ViewOnlyOverride", "ViewOnly"));

        var service = CreateService(dbContext);

        var dto = await service.GetByIdAsync(deviceId);

        dto.Should().NotBeNull();
        dto.Id.Should().Be(deviceId);
    }

    [Fact]
    public async Task ListAsync_excludes_devices_user_cannot_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ListAsync_excludes_devices_user_cannot_view));
        var visibleId = Guid.NewGuid();
        var hiddenId = Guid.NewGuid();

        dbContext.LogicalDevices.Add(new LogicalDevice(visibleId, "Light", "Visible", null, CreateSource("s1"), _now));
        dbContext.LogicalDevices.Add(new LogicalDevice(hiddenId, "Light", "Hidden", null, CreateSource("s2"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, visibleId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(visibleId, true, true, "RolePermissions", null));
        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, hiddenId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(hiddenId, false, false, "RolePermissions", null));

        var service = CreateService(dbContext);

        var result = await service.ListAsync(new LogicalDeviceListFilter());

        result.Items.Should().ContainSingle(i => i.Id == visibleId);
        result.Items.Should().NotContain(i => i.Id == hiddenId);
    }

    [Fact]
    public async Task RenameAsync_user_without_control_throws_Forbidden()
    {
        var deviceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(RenameAsync_user_without_control_throws_Forbidden));
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Bulb", null, CreateSource("s1"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, true, false, "RolePermissions", null));

        var service = CreateService(dbContext);

        var act = () => service.RenameAsync(deviceId, "New Name");

        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
    }

    [Fact]
    public async Task RenameAsync_user_with_ViewOnlyOverride_throws_Forbidden()
    {
        var deviceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(RenameAsync_user_with_ViewOnlyOverride_throws_Forbidden));
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Bulb", null, CreateSource("s1"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, true, false, "ViewOnlyOverride", "ViewOnly"));

        var service = CreateService(dbContext);

        var act = () => service.RenameAsync(deviceId, "New Name");

        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
    }

    [Fact]
    public async Task MergeAsync_requires_control_on_both_target_and_source()
    {
        var targetId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(MergeAsync_requires_control_on_both_target_and_source));
        dbContext.LogicalDevices.Add(new LogicalDevice(targetId, "Light", "Target", null, CreateSource("s1"), _now));
        dbContext.LogicalDevices.Add(new LogicalDevice(sourceId, "Light", "Source", null, CreateSource("s2"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, targetId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(targetId, true, true, "RolePermissions", null));
        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, sourceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(sourceId, true, false, "RolePermissions", null));

        var service = CreateService(dbContext);

        var act = () => service.MergeAsync(targetId, sourceId);

        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
    }

    [Fact]
    public async Task Admin_user_with_DevicesManage_can_perform_structural_mutations()
    {
        var deviceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(Admin_user_with_DevicesManage_can_perform_structural_mutations));
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Bulb", null, CreateSource("s1"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, true, true, "RolePermissions", null));
        GrantManagePermission();

        var service = CreateService(dbContext);

        var act = () => service.RenameAsync(deviceId, "Admin Rename");

        await act.Should().NotThrowAsync<LogicalDeviceForbiddenException>();
    }

    [Fact]
    public async Task A_manager_hidden_from_a_device_can_neither_change_it_nor_merge_it_into_a_visible_one()
    {
        var visibleId = Guid.NewGuid();
        var hiddenId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(A_manager_hidden_from_a_device_can_neither_change_it_nor_merge_it_into_a_visible_one));
        dbContext.LogicalDevices.Add(new LogicalDevice(visibleId, "Light", "Visible", null, CreateSource("s1"), _now));
        dbContext.LogicalDevices.Add(new LogicalDevice(hiddenId, "Light", "Hidden", null, CreateSource("s2"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, visibleId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(visibleId, true, true, "RolePermissions", null));
        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, hiddenId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(hiddenId, false, false, "HiddenOverride", "Hidden"));
        GrantManagePermission();

        var service = CreateService(dbContext);

        await service.Invoking(s => s.RenameAsync(hiddenId, "Renamed")).Should().ThrowAsync<LogicalDeviceNotFoundException>();
        await service.Invoking(s => s.MergeAsync(visibleId, hiddenId)).Should().ThrowAsync<LogicalDeviceNotFoundException>();
        await service.Invoking(s => s.RemoveAsync(hiddenId)).Should().ThrowAsync<LogicalDeviceNotFoundException>();
        await service.Invoking(s => s.RenameAsync(visibleId, "Renamed")).Should().NotThrowAsync();
    }

    [Fact]
    public async Task RenameAsync_user_with_control_but_no_manage_throws_Forbidden()
    {
        var deviceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(RenameAsync_user_with_control_but_no_manage_throws_Forbidden));
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Bulb", null, CreateSource("s1"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, true, true, "RolePermissions", null));

        var service = CreateService(dbContext);

        var act = () => service.RenameAsync(deviceId, "Operator Rename");
        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
    }

    [Fact]
    public async Task DetachSourceAsync_requires_control()
    {
        var deviceId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(DetachSourceAsync_requires_control));
        var source1 = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", "V", _now);
        typeof(DeviceSource).GetProperty("Id")!.SetValue(source1, sourceId);

        var source2 = new DeviceSource(Guid.NewGuid(), "ext-2", "Light", "V", _now);
        var device = new LogicalDevice(deviceId, "Light", "Bulb", null, source1, _now);
        device.AttachSource(source2, _now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, true, false, "RolePermissions", null));
        var service = CreateService(dbContext);

        var act = () => service.DetachSourceAsync(deviceId, sourceId);
        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
    }

    [Fact]
    public async Task PromotePrimaryAsync_requires_control()
    {
        var deviceId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(PromotePrimaryAsync_requires_control));
        var source1 = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", "V", _now);
        typeof(DeviceSource).GetProperty("Id")!.SetValue(source1, sourceId);

        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Bulb", null, source1, _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, true, false, "RolePermissions", null));
        var service = CreateService(dbContext);

        var act = () => service.PromotePrimaryAsync(deviceId, sourceId);
        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
    }

    [Fact]
    public async Task SetFailoverPolicyAsync_requires_control()
    {
        var deviceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(SetFailoverPolicyAsync_requires_control));
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Bulb", null, CreateSource("s1"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, true, false, "RolePermissions", null));
        var service = CreateService(dbContext);

        var act = () => service.SetFailoverPolicyAsync(deviceId, ContractFailoverPolicy.PreferPrimary);
        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
    }

    [Fact]
    public async Task ReorderPrioritiesAsync_requires_control()
    {
        var deviceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(ReorderPrioritiesAsync_requires_control));
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Bulb", null, CreateSource("s1"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, true, false, "RolePermissions", null));
        var service = CreateService(dbContext);

        var act = () => service.ReorderPrioritiesAsync(deviceId, new[] { Guid.NewGuid() });
        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
    }

    [Fact]
    public async Task AssignRoomAsync_requires_control()
    {
        var deviceId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(AssignRoomAsync_requires_control));
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Bulb", null, CreateSource("s1"), _now));
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, deviceId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(deviceId, true, false, "RolePermissions", null));
        var service = CreateService(dbContext);

        var act = () => service.AssignRoomAsync(deviceId, Guid.NewGuid());
        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
    }

    [Fact]
    public async Task DismissMergeSuggestionAsync_requires_control()
    {
        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(DismissMergeSuggestionAsync_requires_control));
        dbContext.SeedLogicalDevices(leftId, rightId);
        var suggestion = new MergeSuggestion(leftId, rightId, Reeve.Domain.Entities.MergeMatchKind.Ieee, "Reason", _now);
        dbContext.MergeSuggestions.Add(suggestion);
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, leftId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(leftId, true, false, "RolePermissions", null));
        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, rightId)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(rightId, true, false, "RolePermissions", null));

        var service = CreateService(dbContext);

        var act = () => service.DismissMergeSuggestionAsync(suggestion.Id);
        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
    }

    [Fact]
    public async Task GetMergeSuggestionsAsync_excludes_suggestions_user_cannot_view()
    {
        var visibleLeft = Guid.NewGuid();
        var visibleRight = Guid.NewGuid();
        var hiddenLeft = Guid.NewGuid();
        var hiddenRight = Guid.NewGuid();

        using var dbContext = TestDbContextFactory.Create(nameof(GetMergeSuggestionsAsync_excludes_suggestions_user_cannot_view));
        dbContext.SeedLogicalDevices(visibleLeft, visibleRight, hiddenLeft, hiddenRight);
        var visibleSuggestion = new MergeSuggestion(visibleLeft, visibleRight, Reeve.Domain.Entities.MergeMatchKind.Ieee, "Visible", _now);
        var hiddenSuggestion = new MergeSuggestion(hiddenLeft, hiddenRight, Reeve.Domain.Entities.MergeMatchKind.Ieee, "Hidden", _now);
        dbContext.MergeSuggestions.AddRange(visibleSuggestion, hiddenSuggestion);
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, visibleLeft)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(visibleLeft, true, false, "RolePermissions", null));
        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, visibleRight)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(visibleRight, true, false, "RolePermissions", null));
        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, hiddenLeft)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(hiddenLeft, false, false, "RolePermissions", null));
        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, hiddenRight)
            .Returns(new Reeve.Contracts.EffectiveDeviceAccessResponse(hiddenRight, true, false, "RolePermissions", null));

        var service = CreateService(dbContext);

        var result = await service.GetMergeSuggestionsAsync();

        result.Should().ContainSingle(s => s.Id == visibleSuggestion.Id);
        result.Should().NotContain(s => s.Id == hiddenSuggestion.Id);
    }

    [Fact]
    public async Task GetMergeSuggestionsAsync_shows_a_device_scoped_token_only_pairs_inside_its_scope()
    {
        var inLeft = Guid.NewGuid();
        var inRight = Guid.NewGuid();
        var outRight = Guid.NewGuid();
        using var dbContext = TestDbContextFactory.Create(nameof(GetMergeSuggestionsAsync_shows_a_device_scoped_token_only_pairs_inside_its_scope));
        dbContext.SeedLogicalDevices(inLeft, inRight, outRight);
        var inside = new MergeSuggestion(inLeft, inRight, Reeve.Domain.Entities.MergeMatchKind.Ieee, "Inside", _now);
        var straddling = new MergeSuggestion(inLeft, outRight, Reeve.Domain.Entities.MergeMatchKind.Ieee, "Straddling", _now);
        dbContext.MergeSuggestions.AddRange(inside, straddling);
        await dbContext.SaveChangesAsync();

        _authorizationService.GetEffectiveDeviceAccessAsync(_userId, Arg.Any<Guid>())
            .Returns(call => new Reeve.Contracts.EffectiveDeviceAccessResponse(call.ArgAt<Guid>(1), true, true, "RolePermissions", null));
        var token = new ClaimsPrincipal();
        _currentUserAccessor.Principal.Returns(token);
        _authorizationService.FilterDevicesWithinPatScopeAsync(token, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlySet<Guid>)call.ArgAt<IReadOnlyCollection<Guid>>(1).Where(id => id != outRight).ToHashSet());

        var result = await CreateService(dbContext).GetMergeSuggestionsAsync();

        result.Select(s => s.Id).Should().Equal(inside.Id);
    }

    private static DeviceSource CreateSource(string externalId, string deviceType = "Light")
    {
        return new DeviceSource(Guid.NewGuid(), externalId, deviceType, "Model", DateTimeOffset.UtcNow);
    }
}
