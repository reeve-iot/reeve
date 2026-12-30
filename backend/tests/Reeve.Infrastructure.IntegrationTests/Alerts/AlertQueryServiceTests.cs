using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using ReeveWorkflow.Core.Model;
using IPatScopeFilter = Reeve.Application.Authorization.IPatScopeFilter;

namespace Reeve.Infrastructure.IntegrationTests.Alerts;

[Collection("InfrastructureIntegration")]
public sealed class AlertQueryServiceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly ISystemClock clock = Substitute.For<ISystemClock>();

    public AlertQueryServiceTests() => clock.UtcNow.Returns(T0);

    private static AlertViewer Viewer(Guid userId, params string[] codes) => new(userId, new HashSet<string>(codes, StringComparer.Ordinal));

    private AlertQueryService Service(ReeveDbContext db) =>
        new(db, db.WorkflowStore(), new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), clock), Substitute.For<IPatScopeFilter>(), clock);

    private static async Task<Guid> SeedAdminAsync(ReeveDbContext db)
    {
        var user = new User(Guid.NewGuid(), $"u{Guid.NewGuid():N}", "Admin", null, UserStatus.Active, false);
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, SeedIds.AdministratorRoleId, T0));
        await db.SaveChangesAsync();
        return user.Id;
    }

    private static Guid SeedDevice(ReeveDbContext db, string name)
    {
        var id = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, id, $"ext/{id:N}", name, "Light", null, DeviceAvailability.Online, T0);
        db.SaveChanges();
        return id;
    }

    private static async Task<AlertRecord> RaiseAsync(ReeveDbContext db, string kind, Dictionary<string, string?> parameters,
        IssueSeverity? severity = null, DateTimeOffset? at = null)
    {
        var definition = AlertKindCatalog.All[kind];
        var fingerprint = AlertFingerprint.Create(definition, parameters);
        await new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>()).RaiseAsync(
            new AlertRaiseRequest(fingerprint, severity ?? definition.Severity ?? IssueSeverity.Error, new AlertPayload("message", null, null, null, null), at ?? T0));
        return (await db.AlertRows.AsNoTracking().SingleAsync(row => row.Fingerprint == fingerprint.Hash)).ToRecordForTest();
    }

    private static Dictionary<string, string?> Device(Guid id) => new() { ["deviceId"] = id.ToString() };

    [Fact]
    public async Task The_box_filter_returns_the_kinds_filed_under_the_box_and_no_others_of_its_area()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var admin = await SeedAdminAsync(db);
        var rejected = await RaiseAsync(db, "tls.certificate_rejected", new() { ["subsystem"] = "secret-provider:vault", ["host"] = "bao.example", ["issuer"] = "CN=Home CA" });
        var denied = await RaiseAsync(db, "egress.denied", new() { ["subsystem"] = "plugin", ["host"] = "example.org", ["port"] = "443" });
        var service = Service(db);

        var certificates = await service.ListAsync(Viewer(admin, PermissionCodes.HomeManage, PermissionCodes.EgressView), new AlertListQuery(BoxId: "certificates"));
        var tab = await service.ListAsync(Viewer(admin, PermissionCodes.HomeManage, PermissionCodes.EgressView), new AlertListQuery(Box: AlertBox.Security));

        certificates.Items.Select(item => item.Alert.Id).Should().Equal(rejected.Id);
        tab.Items.Select(item => item.Alert.Id).Should().BeEquivalentTo([rejected.Id, denied.Id]);
    }

    [Fact]
    public async Task Every_kind_the_badge_counts_is_counted_by_kind_and_listed_under_the_box_the_catalogue_files_it_under()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var admin = await SeedAdminAsync(db);
        var service = Service(db);
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        var viewer = Viewer(admin, AlertKindCatalog.All.Values.Select(kind => kind.ViewPermission).Distinct().ToArray());
        var kinds = AlertKindCatalog.All.Values.Where(kind => kind.SubjectType is null && kind.Severity is null or >= IssueSeverity.Warning).ToList();
        foreach (var kind in kinds)
        {
            var parameters = kind.FingerprintParameters.ToDictionary(name => name, string? (name) => name switch
            {
                "pluginInstanceId" => instance.ToString(),
                "port" => "443",
                _ => $"{name}-{kind.Code}"
            });
            await RaiseAsync(db, kind.Code, parameters, kind.Severity ?? IssueSeverity.Error);
        }

        var counted = await service.CountAttentionByKindAsync(viewer);

        foreach (var kind in kinds)
        {
            counted.GetValueOrDefault(kind.Code).Should().Be(1, kind.Code);
            var inBox = await service.ListAsync(viewer, new AlertListQuery(BoxId: kind.BoxId, NeedsAttention: true));
            inBox.Items.Select(item => item.Alert.Kind).Should().Contain(kind.Code, $"{kind.Code} is filed under {kind.BoxId}");
            inBox.Items.Select(item => item.Alert.Kind).Should().NotBeEmpty().And.OnlyContain(code => AlertKindCatalog.All[code].BoxId == kind.BoxId);
            (await service.ListAsync(viewer, new AlertListQuery(Box: kind.Box, NeedsAttention: true))).Items.Select(item => item.Alert.Kind)
                .Should().Contain(kind.Code, "the tab's badge counts it");
        }
    }

    [Fact]
    public async Task A_viewer_without_access_to_a_device_never_gets_its_alert_from_the_list_the_counts_or_a_point_read()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var seeing = await SeedAdminAsync(db);
        var blind = await SeedAdminAsync(db);
        var shared = SeedDevice(db, "Shared");
        var secret = SeedDevice(db, "Secret");
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(blind, secret, DeviceAccessOverrideMode.Hidden, T0));
        await db.SaveChangesAsync();
        var sharedAlert = await RaiseAsync(db, "device.dependencies_broken", Device(shared));
        var secretAlert = await RaiseAsync(db, "device.dependencies_broken", Device(secret));
        var service = Service(db);

        var forSeeing = await service.ListAsync(Viewer(seeing, PermissionCodes.DevicesManage), new AlertListQuery());
        var forBlind = await service.ListAsync(Viewer(blind, PermissionCodes.DevicesManage), new AlertListQuery());

        forSeeing.Items.Select(item => item.Alert.Id).Should().BeEquivalentTo([sharedAlert.Id, secretAlert.Id]);
        forBlind.Items.Select(item => item.Alert.Id).Should().Equal(sharedAlert.Id);
        (forBlind.Total, forBlind.AttentionCount).Should().Be((1, 1));
        (await service.GetAsync(Viewer(blind, PermissionCodes.DevicesManage), secretAlert.Id)).Should().BeNull();
        (await service.GetAsync(Viewer(seeing, PermissionCodes.DevicesManage), secretAlert.Id)).Should().NotBeNull();
        (await service.ListAsync(Viewer(blind, PermissionCodes.DevicesManage),
            new AlertListQuery(SubjectType: AlertSubjectType.Device, SubjectId: secret))).Total.Should().Be(0);
        (await service.ListAsync(Viewer(seeing, PermissionCodes.DevicesManage),
            new AlertListQuery(SubjectType: AlertSubjectType.Device, SubjectId: secret))).Items.Should().ContainSingle();
    }

    [Fact]
    public async Task A_scene_alert_follows_the_scene_read_so_a_hidden_scene_is_never_named()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var seeing = await SeedAdminAsync(db);
        var blind = await SeedAdminAsync(db);
        var shared = new Scene(Guid.NewGuid(), "Shared scene", null, null, null, true, seeing, T0);
        var secret = new Scene(Guid.NewGuid(), "Secret scene", null, null, null, true, seeing, T0);
        db.Scenes.AddRange(shared, secret);
        db.SceneAccessOverrides.Add(new SceneAccessOverride(blind, secret.Id, SceneAccessOverrideMode.Hidden, T0));
        await db.SaveChangesAsync();
        var sharedAlert = await RaiseAsync(db, "scene.references_missing", new() { ["sceneId"] = shared.Id.ToString() });
        var secretAlert = await RaiseAsync(db, "scene.references_missing", new() { ["sceneId"] = secret.Id.ToString() });
        var service = Service(db);

        (await service.ListAsync(Viewer(seeing, PermissionCodes.ScenesManage), new AlertListQuery())).Items.Select(item => item.Alert.Id)
            .Should().BeEquivalentTo([sharedAlert.Id, secretAlert.Id]);
        (await service.ListAsync(Viewer(blind, PermissionCodes.ScenesManage), new AlertListQuery())).Items.Select(item => item.Alert.Id)
            .Should().Equal(sharedAlert.Id);
        (await service.GetAsync(Viewer(blind, PermissionCodes.ScenesManage), secretAlert.Id)).Should().BeNull();
        (await service.ListAsync(Viewer(seeing, PermissionCodes.ScenesManage),
            new AlertListQuery(SubjectType: AlertSubjectType.Scene, SubjectId: secret.Id))).Items.Should().ContainSingle();
    }

    [Fact]
    public async Task A_workflow_alert_is_shown_to_the_workflow_owner_only_so_its_name_stays_private()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var owner = await SeedAdminAsync(db);
        var other = await SeedAdminAsync(db);
        var owned = new Workflow(Guid.NewGuid(), "Owned workflow", null, owner, T0, null, null, null);
        db.WorkflowStore().Workflows.Add(owned);
        await db.WorkflowStore().SaveChangesAsync();
        var alert = await RaiseAsync(db, "workflow.scripting_switched_off", new() { ["workflowId"] = owned.Id.ToString("D") });
        var service = Service(db);

        (await service.ListAsync(Viewer(owner, PermissionCodes.AutomationsManage), new AlertListQuery())).Items.Select(item => item.Alert.Id)
            .Should().Equal(alert.Id);
        (await service.ListAsync(Viewer(other, PermissionCodes.AutomationsManage), new AlertListQuery())).Items.Should().BeEmpty();
        (await service.GetAsync(Viewer(other, PermissionCodes.AutomationsManage), alert.Id)).Should().BeNull();
        (await service.UsersWhoMaySeeAsync(alert.Id)).Should().Contain(owner).And.NotContain(other);
        (await service.ListAsync(Viewer(owner, PermissionCodes.AutomationsManage),
            new AlertListQuery(SubjectType: AlertSubjectType.Workflow, SubjectId: owned.Id))).Items.Should().ContainSingle();
        (await service.ListAsync(Viewer(owner, PermissionCodes.AutomationsManage),
            new AlertListQuery(SubjectType: AlertSubjectType.Workflow, SubjectId: Guid.NewGuid()))).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_workflow_alert_whose_workflow_is_gone_is_shown_to_every_holder_so_it_can_be_acknowledged()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var viewer = await SeedAdminAsync(db);
        var alert = await RaiseAsync(db, "workflow.scripting_switched_off", new() { ["workflowId"] = Guid.NewGuid().ToString("D") });

        (await Service(db).ListAsync(Viewer(viewer, PermissionCodes.AutomationsManage), new AlertListQuery())).Items.Select(item => item.Alert.Id)
            .Should().Equal(alert.Id);
    }

    [Fact]
    public async Task A_workflow_alert_whose_owner_is_disabled_is_shown_to_every_holder()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var viewer = await SeedAdminAsync(db);
        var disabled = new User(Guid.NewGuid(), $"u{Guid.NewGuid():N}", "Off", null, UserStatus.Disabled, false);
        db.Users.Add(disabled);
        db.UserRoles.Add(new UserRole(disabled.Id, SeedIds.AdministratorRoleId, T0));
        await db.SaveChangesAsync();
        var workflow = new Workflow(Guid.NewGuid(), "Left behind", null, disabled.Id, T0, null, null, null);
        db.WorkflowStore().Workflows.Add(workflow);
        await db.WorkflowStore().SaveChangesAsync();
        var alert = await RaiseAsync(db, "workflow.scripting_switched_off", new() { ["workflowId"] = workflow.Id.ToString("D") });

        (await Service(db).ListAsync(Viewer(viewer, PermissionCodes.AutomationsManage), new AlertListQuery())).Items.Select(item => item.Alert.Id)
            .Should().Equal(alert.Id);
    }

    [Fact]
    public async Task A_scene_subject_filter_without_an_id_returns_scene_alerts_only()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var admin = await SeedAdminAsync(db);
        var scene = new Scene(Guid.NewGuid(), "Scene", null, null, null, true, admin, T0);
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();
        var sceneAlert = await RaiseAsync(db, "scene.references_missing", new() { ["sceneId"] = scene.Id.ToString() });
        await RaiseAsync(db, "device.dependencies_broken", Device(SeedDevice(db, "Lamp")));
        var viewer = Viewer(admin, PermissionCodes.ScenesManage, PermissionCodes.DevicesManage);

        (await Service(db).ListAsync(viewer, new AlertListQuery(SubjectType: AlertSubjectType.Scene))).Items
            .Select(item => item.Alert.Id).Should().Equal(sceneAlert.Id);
    }

    [Fact]
    public async Task An_automation_alert_is_visible_only_to_its_creator_while_the_creator_can_see_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var owner = await SeedAdminAsync(db);
        var other = await SeedAdminAsync(db);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, owner, T0, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, owner, T0, null);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        var alert = await RaiseAsync(db, "automation.disabled", new() { ["automationId"] = automation.Id.ToString() });
        var service = Service(db);

        (await service.ListAsync(Viewer(owner, PermissionCodes.AutomationsManage), new AlertListQuery())).Items.Select(i => i.Alert.Id).Should().Equal(alert.Id);
        (await service.ListAsync(Viewer(other, PermissionCodes.AutomationsManage), new AlertListQuery())).Total.Should().Be(0);
        (await service.GetAsync(Viewer(other, PermissionCodes.AutomationsManage), alert.Id)).Should().BeNull();
    }

    [Fact]
    public async Task An_automation_alert_nobody_can_own_goes_to_every_holder_of_the_view_permission_so_it_can_be_handled_and_purged()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var holder = await SeedAdminAsync(db);
        var disabledCreator = new User(Guid.NewGuid(), $"u{Guid.NewGuid():N}", "Gone", null, UserStatus.Disabled, false);
        db.Users.Add(disabledCreator);
        await db.SaveChangesAsync();
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, disabledCreator.Id, T0, null);
        await db.SeedWorkflowAsync(workflow);
        var orphaned = new Automation(Guid.NewGuid(), "Orphan", null, workflow.Id, null, true, false, disabledCreator.Id, T0, null);
        db.Automations.Add(orphaned);
        await db.SaveChangesAsync();
        var disabledAlert = await RaiseAsync(db, "automation.disabled", new() { ["automationId"] = orphaned.Id.ToString() });
        var deletedAlert = await RaiseAsync(db, "automation.disabled", new() { ["automationId"] = Guid.NewGuid().ToString() });
        var service = Service(db);

        var page = await service.ListAsync(Viewer(holder, PermissionCodes.AutomationsManage), new AlertListQuery());

        page.Items.Select(item => item.Alert.Id).Should().BeEquivalentTo([disabledAlert.Id, deletedAlert.Id]);
        (await service.UsersWhoMaySeeAsync(deletedAlert.Id)).Should().Contain(holder);
        (await service.ListAsync(Viewer(holder, PermissionCodes.DevicesManage), new AlertListQuery())).Total.Should().Be(0);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task An_automation_alert_whose_creator_keeps_a_role_but_cannot_see_it_still_goes_to_every_holder_of_the_view_permission(bool creatorIsActive, bool creatorRoleHoldsTheView)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var holder = await SeedAdminAsync(db);
        var creator = new User(Guid.NewGuid(), $"u{Guid.NewGuid():N}", "Creator", null, creatorIsActive ? UserStatus.Active : UserStatus.Disabled, false);
        db.Users.Add(creator);
        db.UserRoles.Add(new UserRole(creator.Id, creatorRoleHoldsTheView ? SeedIds.AdministratorRoleId : SeedIds.HouseholdMemberRoleId, T0));
        await db.SaveChangesAsync();
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, creator.Id, T0, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Orphan", null, workflow.Id, null, true, false, creator.Id, T0, null);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        var alert = await RaiseAsync(db, "automation.disabled", new() { ["automationId"] = automation.Id.ToString() });

        var page = await Service(db).ListAsync(Viewer(holder, PermissionCodes.AutomationsManage), new AlertListQuery());

        page.Items.Select(item => item.Alert.Id).Should().Equal(alert.Id);
    }

    [Fact]
    public async Task The_automation_subject_filter_returns_only_the_alerts_of_that_automation()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var owner = await SeedAdminAsync(db);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, owner, T0, null);
        await db.SeedWorkflowAsync(workflow);
        var first = new Automation(Guid.NewGuid(), "A", null, workflow.Id, null, true, false, owner, T0, null);
        var second = new Automation(Guid.NewGuid(), "B", null, workflow.Id, null, true, false, owner, T0, null);
        db.Automations.AddRange(first, second);
        await db.SaveChangesAsync();
        var wanted = await RaiseAsync(db, "automation.disabled", new() { ["automationId"] = first.Id.ToString() });
        await RaiseAsync(db, "automation.disabled", new() { ["automationId"] = second.Id.ToString() });

        var page = await Service(db).ListAsync(Viewer(owner, PermissionCodes.AutomationsManage),
            new AlertListQuery(SubjectType: AlertSubjectType.Automation, SubjectId: first.Id));

        page.Items.Select(item => item.Alert.Id).Should().Equal(wanted.Id);
    }

    [Fact]
    public async Task A_token_scoped_away_from_a_device_never_gets_its_alert_from_the_list_the_counts_or_a_point_read()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = await SeedAdminAsync(db);
        var inScope = SeedDevice(db, "In");
        var outOfScope = SeedDevice(db, "Out");
        var inAlert = await RaiseAsync(db, "device.dependencies_broken", Device(inScope));
        var outAlert = await RaiseAsync(db, "device.dependencies_broken", Device(outOfScope));
        var patScope = Substitute.For<IPatScopeFilter>();
        patScope.FilterAllowedDevicesAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlySet<Guid>>(call.Arg<IReadOnlyCollection<Guid>>().Where(id => id == inScope).ToHashSet()));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.ToString()),
            new Claim(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()),
            new Claim(PatScopeClaims.ScopeJsonClaim, "{}")
        ], "pat"));
        var service = new AlertQueryService(db, db.WorkflowStore(), new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), clock), patScope, clock);
        var viewer = new AlertViewer(user, new HashSet<string>([PermissionCodes.DevicesManage], StringComparer.Ordinal), principal);

        var page = await service.ListAsync(viewer, new AlertListQuery());

        page.Items.Select(item => item.Alert.Id).Should().Equal(inAlert.Id);
        (page.Total, page.AttentionCount).Should().Be((1, 1));
        (await service.GetAsync(viewer, outAlert.Id)).Should().BeNull();
    }

    [Fact]
    public async Task A_disabled_user_is_not_in_the_audience_of_a_device_alert()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var active = await SeedAdminAsync(db);
        var disabled = new User(Guid.NewGuid(), $"u{Guid.NewGuid():N}", "Off", null, UserStatus.Disabled, false);
        db.Users.Add(disabled);
        db.UserRoles.Add(new UserRole(disabled.Id, SeedIds.AdministratorRoleId, T0));
        await db.SaveChangesAsync();
        var alert = await RaiseAsync(db, "device.dependencies_broken", Device(SeedDevice(db, "Lamp")));

        var audience = await Service(db).UsersWhoMaySeeAsync(alert.Id);

        audience.Should().Contain(active);
        audience.Should().NotContain(disabled.Id);
    }

    [Fact]
    public async Task A_viewer_never_gets_a_kind_whose_view_permission_they_do_not_hold_even_with_access_to_its_subject()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = await SeedAdminAsync(db);
        var device = SeedDevice(db, "Lamp");
        await RaiseAsync(db, "device.dependencies_broken", Device(device));
        await RaiseAsync(db, "egress.denied", new() { ["subsystem"] = "s", ["host"] = "h", ["port"] = "1" });

        var page = await Service(db).ListAsync(Viewer(user, PermissionCodes.IntegrationsManage), new AlertListQuery());

        page.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Bubble_includes_only_alerts_the_viewer_may_see_and_that_need_attention()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = await SeedAdminAsync(db);
        var visible = await RaiseAsync(db, "egress.denied", new() { ["subsystem"] = "s", ["host"] = "h", ["port"] = "1" });
        await db.AlertUserStates.AddAsync(new AlertUserStateRow { UserId = user, PreviousSignInAtUtc = T0.AddMinutes(-1) });
        await db.SaveChangesAsync();

        var page = await Service(db).BubbleAsync(Viewer(user, PermissionCodes.EgressView));
        var refused = await Service(db).BubbleAsync(Viewer(user));

        page.Items.Select(item => item.Alert.Id).Should().Equal(visible.Id);
        (page.Total, page.AttentionCount).Should().Be((1, 1));
        refused.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Bubble_dismissal_is_idempotent_scoped_to_the_user_and_expires_when_attention_epoch_changes()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = await SeedAdminAsync(db);
        var other = await SeedAdminAsync(db);
        var alert = await RaiseAsync(db, "egress.denied", new() { ["subsystem"] = "s", ["host"] = "h", ["port"] = "1" });
        await db.AlertUserStates.AddRangeAsync(
            new AlertUserStateRow { UserId = user, PreviousSignInAtUtc = T0.AddMinutes(-1) },
            new AlertUserStateRow { UserId = other, PreviousSignInAtUtc = T0.AddMinutes(-1) });
        await db.SaveChangesAsync();
        var viewer = Viewer(user, PermissionCodes.EgressView);
        var otherViewer = Viewer(other, PermissionCodes.EgressView);
        var service = Service(db);

        (await service.DismissFromBubbleAsync(viewer, alert.Id)).Should().BeTrue();
        (await service.DismissFromBubbleAsync(viewer, alert.Id)).Should().BeTrue();
        (await service.DismissFromBubbleAsync(viewer, Guid.NewGuid())).Should().BeFalse();
        (await service.BubbleAsync(viewer)).Items.Should().BeEmpty();
        (await service.BubbleAsync(otherViewer)).Items.Select(item => item.Alert.Id).Should().Equal(alert.Id);

        var fingerprint = AlertFingerprint.Create(AlertKindCatalog.All["egress.denied"],
            new Dictionary<string, string?> { ["subsystem"] = "s", ["host"] = "h", ["port"] = "1" });
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        await registry.AcknowledgeAsync(fingerprint.Hash, user, T0.AddMinutes(1));
        await registry.ClearAsync(fingerprint.Hash, T0.AddMinutes(2));
        await registry.RaiseAsync(new AlertRaiseRequest(
            fingerprint, IssueSeverity.Error, new AlertPayload("again", null, null, null, null), T0.AddMinutes(3)));

        var returned = await service.BubbleAsync(viewer);
        returned.Items.Select(item => item.Alert.Id).Should().Equal(alert.Id);
        returned.Items.Single().Alert.AttentionEpoch.Should().BeGreaterThan(alert.AttentionEpoch);
    }

    [Fact]
    public async Task The_audience_of_a_device_alert_is_the_users_who_may_see_the_device_and_hold_the_view_permission()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var seeing = await SeedAdminAsync(db);
        var blind = await SeedAdminAsync(db);
        var device = SeedDevice(db, "Secret");
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(blind, device, DeviceAccessOverrideMode.Hidden, T0));
        await db.SaveChangesAsync();
        var alert = await RaiseAsync(db, "device.dependencies_broken", Device(device));

        var audience = await Service(db).UsersWhoMaySeeAsync(alert.Id);

        audience.Should().Contain(seeing);
        audience.Should().NotContain(blind);
    }

    [Fact]
    public async Task The_attention_filter_and_count_agree_with_the_domain_rule_for_every_state_an_alert_can_be_in()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = await SeedAdminAsync(db);
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var open = await RaiseAsync(db, "tls.certificate_rejected", new() { ["subsystem"] = "a", ["host"] = "open", ["issuer"] = "i" });
        var acknowledged = await RaiseAsync(db, "tls.certificate_rejected", new() { ["subsystem"] = "a", ["host"] = "acked", ["issuer"] = "i" });
        var snoozed = await RaiseAsync(db, "tls.certificate_rejected", new() { ["subsystem"] = "a", ["host"] = "snoozed", ["issuer"] = "i" });
        var expiredSnooze = await RaiseAsync(db, "tls.certificate_rejected", new() { ["subsystem"] = "a", ["host"] = "expired", ["issuer"] = "i" });
        var silenced = await RaiseAsync(db, "tls.certificate_rejected", new() { ["subsystem"] = "a", ["host"] = "silenced", ["issuer"] = "i" });
        var resolved = await RaiseAsync(db, "workload.volumes_awaiting_decision", new() { ["volumeId"] = "v" }, IssueSeverity.Warning);
        await registry.AcknowledgeAsync(acknowledged.Fingerprint, user, T0);
        await registry.SnoozeAsync(snoozed.Fingerprint, TimeSpan.FromHours(1), user, null, T0);
        await registry.SnoozeAsync(expiredSnooze.Fingerprint, TimeSpan.FromHours(1), user, null, T0.AddHours(-2));
        await registry.SilenceAsync(silenced.Fingerprint, user, null, T0);
        await registry.ClearAsync(resolved.Fingerprint, T0);
        var viewer = Viewer(user, PermissionCodes.HomeManage, PermissionCodes.IntegrationsManage);
        var service = Service(db);

        var all = await service.ListAsync(viewer, new AlertListQuery());
        var needing = await service.ListAsync(viewer, new AlertListQuery(NeedsAttention: true));
        var notNeeding = await service.ListAsync(viewer, new AlertListQuery(NeedsAttention: false));

        all.Items.ToDictionary(item => item.Alert.Id, item => item.NeedsAttention).Where(pair => pair.Value).Select(pair => pair.Key)
            .Should().BeEquivalentTo(needing.Items.Select(item => item.Alert.Id));
        needing.Items.Select(item => item.Alert.Id).Should().BeEquivalentTo([open.Id, expiredSnooze.Id]);
        notNeeding.Items.Select(item => item.Alert.Id).Should().BeEquivalentTo([acknowledged.Id, snoozed.Id, silenced.Id, resolved.Id]);
        (all.AttentionCount, all.Total).Should().Be((2, 6));
    }

    [Fact]
    public async Task The_worst_severity_by_kind_keeps_acknowledged_snoozed_and_silenced_alerts_open_and_out_of_attention()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = await SeedAdminAsync(db);
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var plugin = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(plugin, "plugin.test", "Instance", true, T0));
        await db.SaveChangesAsync();
        Dictionary<string, string?> Issue(string code) => new() { ["pluginInstanceId"] = plugin.ToString("D"), ["code"] = code };
        var refused = await RaiseAsync(db, "configuration.invalid", new() { ["feature"] = "egress", ["replica"] = "reeve-1" }, IssueSeverity.Error);
        await RaiseAsync(db, "configuration.pending", new() { ["feature"] = "egress", ["replica"] = "reeve-2" }, IssueSeverity.Warning);
        var snoozed = await RaiseAsync(db, "plugin.issue", Issue("snoozed"), IssueSeverity.Error);
        var silenced = await RaiseAsync(db, "plugin.issue", Issue("silenced"), IssueSeverity.Critical);
        await RaiseAsync(db, "plugin.issue", Issue("open"), IssueSeverity.Warning);
        var resolved = await RaiseAsync(db, "workload.volumes_awaiting_decision", new() { ["volumeId"] = "v" }, IssueSeverity.Warning);
        await registry.AcknowledgeAsync(refused.Fingerprint, user, T0);
        await registry.SnoozeAsync(snoozed.Fingerprint, TimeSpan.FromHours(1), user, null, T0);
        await registry.SilenceAsync(silenced.Fingerprint, user, null, T0);
        await registry.ClearAsync(resolved.Fingerprint, T0);

        var worst = await Service(db).WorstSeverityByKindAsync(Viewer(user, PermissionCodes.HomeManage, PermissionCodes.IntegrationsManage));

        worst.Should().BeEquivalentTo(new Dictionary<string, AlertKindSeverities>
        {
            ["configuration.invalid"] = new(IssueSeverity.Error, null),
            ["configuration.pending"] = new(IssueSeverity.Warning, IssueSeverity.Warning),
            ["plugin.issue"] = new(IssueSeverity.Critical, IssueSeverity.Warning),
        });
    }

    [Fact]
    public async Task The_critical_count_covers_every_matching_critical_alert_beyond_the_page_and_follows_the_filters()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = await SeedAdminAsync(db);
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var plugin = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(plugin, "plugin.test", "Instance", true, T0));
        await db.SaveChangesAsync();
        Dictionary<string, string?> Issue(string code) => new() { ["pluginInstanceId"] = plugin.ToString("D"), ["code"] = code };
        var acknowledged = await RaiseAsync(db, "plugin.issue", Issue("c1"), IssueSeverity.Critical);
        await RaiseAsync(db, "plugin.issue", Issue("c2"), IssueSeverity.Critical);
        await RaiseAsync(db, "plugin.issue", Issue("c3"), IssueSeverity.Critical);
        await RaiseAsync(db, "plugin.issue", Issue("w1"), IssueSeverity.Warning);
        await RaiseAsync(db, "plugin.issue", Issue("e1"), IssueSeverity.Error);
        await registry.AcknowledgeAsync(acknowledged.Fingerprint, user, T0);
        var viewer = Viewer(user, PermissionCodes.IntegrationsManage);
        var service = Service(db);

        var all = await service.ListAsync(viewer, new AlertListQuery(Limit: 1));
        var attention = await service.ListAsync(viewer, new AlertListQuery(NeedsAttention: true, Limit: 1));

        (all.Total, all.CriticalCount, all.Items.Count).Should().Be((5, 3, 1));
        (attention.Total, attention.CriticalCount).Should().Be((4, 2));
    }

    [Fact]
    public async Task The_state_severity_and_box_filters_narrow_the_viewable_alerts()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = await SeedAdminAsync(db);
        await RaiseAsync(db, "tls.certificate_rejected", new() { ["subsystem"] = "a", ["host"] = "h", ["issuer"] = "i" });
        var volume = await RaiseAsync(db, "workload.volumes_awaiting_decision", new() { ["volumeId"] = "v" }, IssueSeverity.Warning);
        var viewer = Viewer(user, PermissionCodes.HomeManage, PermissionCodes.IntegrationsManage);
        var service = Service(db);

        (await service.ListAsync(viewer, new AlertListQuery(Box: AlertBox.PluginsAndWorkloads))).Items.Select(i => i.Alert.Id).Should().Equal(volume.Id);
        (await service.ListAsync(viewer, new AlertListQuery(MinimumSeverity: IssueSeverity.Error))).Items.Should().ContainSingle(i => i.Alert.Kind == "tls.certificate_rejected");
        (await service.ListAsync(viewer, new AlertListQuery(State: AlertState.Resolved))).Total.Should().Be(0);
    }

    [Fact]
    public async Task An_open_alert_is_listed_by_its_last_change_and_a_resolved_one_by_its_end()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = await SeedAdminAsync(db);
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        Task<AlertRecord> Volume(string id, DateTimeOffset at) =>
            RaiseAsync(db, "workload.volumes_awaiting_decision", new() { ["volumeId"] = id }, IssueSeverity.Warning, at);
        var stoodLong = await Volume("stood-long", T0.AddDays(-60));
        var stoodShort = await Volume("stood-short", T0.AddDays(-5));
        var older = await Volume("older", T0.AddDays(-3));
        var newer = await Volume("newer", T0.AddDays(-2));
        await registry.ClearAsync(stoodShort.Fingerprint, T0.AddDays(-4));
        await registry.ClearAsync(stoodLong.Fingerprint, T0.AddDays(-1));

        var page = await Service(db).ListAsync(Viewer(user, PermissionCodes.IntegrationsManage), new AlertListQuery());

        page.Items.Select(item => item.Alert.Id).Should().Equal(stoodLong.Id, newer.Id, older.Id, stoodShort.Id);
    }

    [Fact]
    public async Task The_severity_ceiling_and_the_suppression_mode_leave_a_page_and_a_total_that_hold_only_matching_alerts()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var user = await SeedAdminAsync(db);
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var plugin = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(plugin, "plugin.test", "Instance", true, T0));
        await db.SaveChangesAsync();
        Dictionary<string, string?> Issue(string code) => new() { ["pluginInstanceId"] = plugin.ToString("D"), ["code"] = code };
        var info = await RaiseAsync(db, "plugin.issue", Issue("info"), IssueSeverity.Info);
        var infoOther = await RaiseAsync(db, "plugin.issue", Issue("info2"), IssueSeverity.Info);
        var warning = await RaiseAsync(db, "plugin.issue", Issue("warning"), IssueSeverity.Warning);
        var snoozed = await RaiseAsync(db, "plugin.issue", Issue("snoozed"));
        var expiredSnooze = await RaiseAsync(db, "plugin.issue", Issue("expired"));
        var silenced = await RaiseAsync(db, "plugin.issue", Issue("silenced"));
        var both = await RaiseAsync(db, "plugin.issue", Issue("both"));
        var escalated = await RaiseAsync(db, "plugin.issue", Issue("escalated"));
        var endsNow = await RaiseAsync(db, "plugin.issue", Issue("endsnow"));
        await registry.SnoozeAsync(escalated.Fingerprint, TimeSpan.FromHours(1), user, null, T0);
        await registry.SilenceAsync(escalated.Fingerprint, user, null, T0);
        await RaiseAsync(db, "plugin.issue", Issue("escalated"), IssueSeverity.Critical);
        await registry.SnoozeAsync(endsNow.Fingerprint, TimeSpan.FromHours(1), user, null, T0.AddHours(-1));
        await registry.SnoozeAsync(snoozed.Fingerprint, TimeSpan.FromHours(1), user, null, T0);
        await registry.SnoozeAsync(expiredSnooze.Fingerprint, TimeSpan.FromHours(1), user, null, T0.AddHours(-2));
        await registry.SilenceAsync(silenced.Fingerprint, user, null, T0);
        await registry.SnoozeAsync(both.Fingerprint, TimeSpan.FromHours(1), user, null, T0);
        await registry.SilenceAsync(both.Fingerprint, user, null, T0);
        var viewer = Viewer(user, PermissionCodes.HomeManage, PermissionCodes.IntegrationsManage);
        var service = Service(db);

        var infoOnly = await service.ListAsync(viewer, new AlertListQuery(MaximumSeverity: IssueSeverity.Info, Limit: 1));
        var upToWarning = await service.ListAsync(viewer, new AlertListQuery(MaximumSeverity: IssueSeverity.Warning));
        var snoozedPage = await service.ListAsync(viewer, new AlertListQuery(SuppressedBy: AlertSuppressionMode.Snoozed));
        var silencedPage = await service.ListAsync(viewer, new AlertListQuery(SuppressedBy: AlertSuppressionMode.Silenced));
        var silencedFirst = await service.ListAsync(viewer, new AlertListQuery(SuppressedBy: AlertSuppressionMode.Silenced, Limit: 1));
        var band = await service.ListAsync(viewer, new AlertListQuery(MinimumSeverity: IssueSeverity.Warning, MaximumSeverity: IssueSeverity.Warning));

        (infoOnly.Total, infoOnly.Items.Count).Should().Be((2, 1));
        infoOnly.Items.Single().Alert.Severity.Should().Be(IssueSeverity.Info);
        upToWarning.Items.Select(item => item.Alert.Id).Should().BeEquivalentTo([info.Id, infoOther.Id, warning.Id]);
        snoozedPage.Items.Select(item => item.Alert.Id).Should().BeEquivalentTo([snoozed.Id, both.Id]);
        snoozedPage.Total.Should().Be(2);
        silencedPage.Items.Select(item => item.Alert.Id).Should().BeEquivalentTo([silenced.Id, both.Id]);
        (silencedFirst.Total, silencedFirst.Items.Count).Should().Be((2, 1));
        band.Items.Select(item => item.Alert.Id).Should().Equal(warning.Id);
    }
}

internal static class AlertRowTestExtensions
{
    public static AlertRecord ToRecordForTest(this AlertRow row) => new(row.Id, row.Fingerprint, row.Kind, new Dictionary<string, string>(), row.PluginInstanceId,
        row.Severity, row.Lifecycle, new AlertPayload(row.Message, row.FixHint, row.RepairFlowId, row.DocsUrl, row.MetadataJson), row.Active, row.State,
        row.Occurrence, row.OccurrenceCount, row.FirstSeenAtUtc, row.LastSeenAtUtc, row.ResolvedAtUtc, row.AttentionEpoch, row.AttentionSinceUtc,
        row.AcknowledgedOccurrence, row.AcknowledgedSeverity, row.AcknowledgedBy, row.AcknowledgedAtUtc);
}
