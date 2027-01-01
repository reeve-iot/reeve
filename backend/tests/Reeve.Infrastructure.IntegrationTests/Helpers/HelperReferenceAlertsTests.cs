using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Expressions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperReferenceAlertsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static HelperReferenceAlerts Reconciler(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new HelperReferenceAlerts(db, new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>()),
            new EfOpenAlertReader(scopes), new TestClock(Now));
    }

    private static async Task<List<AlertRow>> ReconciledAsync(ReeveDbContext db)
    {
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        return await db.AlertRows.AsNoTracking().Where(row => row.Active && row.Kind == HelperReferenceAlerts.Kind).ToListAsync();
    }

    private static LogicalDevice AddDevice(ReeveDbContext db, string name)
    {
        var id = Guid.NewGuid();
        return LogicalDeviceTestBuilder.AddLogicalDevice(db, id, $"ext-{id:N}", name, "Light", null, DeviceAvailability.Online, Now);
    }

    private static Helper AddHelper(ReeveDbContext db, Guid userId, string name, Guid? deviceId = null)
    {
        var helper = new Helper(Guid.NewGuid(), HelperType.Boolean, name, name, "false", "{}", deviceId, userId, Now);
        db.Helpers.Add(helper);
        return helper;
    }

    private static Helper AddExpression(ReeveDbContext db, Guid userId, string name, string expression)
    {
        var helper = new Helper(Guid.NewGuid(), HelperType.ExpressionDerived, name, name, "null", "{}", null, userId, Now,
            resultType: "Boolean?");
        helper.SetExpression(expression, 100, Now);
        db.Helpers.Add(helper);
        AddDependencies(db, helper.Id, expression);
        return helper;
    }

    private static void AddDependencies(ReeveDbContext db, Guid helperId, string expression)
    {
        foreach (var key in ExpressionDependencyWalker.Instance.DependenciesFromSource(expression))
            db.HelperExpressionDependencies.Add(new HelperExpressionDependency(Guid.NewGuid(), helperId, key, Now));
    }

    private static Guid SeedUser(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        return userId;
    }

    private static Task<LogicalDevice> DeviceAsync(ReeveDbContext db, Guid id) =>
        db.LogicalDevices.Include(device => device.Sources).SingleAsync(device => device.Id == id);

    [Fact]
    public async Task A_rename_by_a_person_raises_the_alert_once_and_renaming_back_clears_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = SeedUser(db);
        var kitchen = AddDevice(db, "Kitchen");
        AddExpression(db, userId, "warm", "${device.Kitchen.light.isOn}");

        (await ReconciledAsync(db)).Should().BeEmpty("the device exists although it has reported no state");

        (await DeviceAsync(db, kitchen.Id)).Rename("Pantry", Now.AddMinutes(1));
        var raised = (await ReconciledAsync(db)).Should().ContainSingle().Subject;
        raised.Message.Should().Contain("'warm'").And.Contain("no device is named 'Kitchen'");
        var again = (await ReconciledAsync(db)).Should().ContainSingle().Subject;
        again.OccurrenceCount.Should().Be(raised.OccurrenceCount, "an unchanged problem is not raised again");

        (await DeviceAsync(db, kitchen.Id)).Rename("Kitchen", Now.AddMinutes(2));
        (await ReconciledAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_rename_by_the_source_raises_the_alert()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = SeedUser(db);
        var kitchen = AddDevice(db, "Kitchen");
        AddExpression(db, userId, "warm", "${device.Kitchen.light.isOn}");
        (await ReconciledAsync(db)).Should().BeEmpty();

        var device = await DeviceAsync(db, kitchen.Id);
        device.RecordSourceReportedName(device.Sources.Single().Id, "Galley", Now.AddMinutes(1));

        (await ReconciledAsync(db)).Should().ContainSingle().Which.Message.Should().Contain("no device is named 'Kitchen'");
    }

    [Fact]
    public async Task A_second_device_of_the_name_raises_the_alert_and_renaming_or_retiring_it_clears_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = SeedUser(db);
        AddDevice(db, "Lamp");
        AddExpression(db, userId, "lit", "${device.Lamp.light.isOn}");
        (await ReconciledAsync(db)).Should().BeEmpty();

        var twin = AddDevice(db, "Lamp");
        (await ReconciledAsync(db)).Should().ContainSingle().Which.Message
            .Should().Contain("more than one device is named 'Lamp'");

        (await DeviceAsync(db, twin.Id)).Rename("Desk", Now.AddMinutes(1));
        (await ReconciledAsync(db)).Should().BeEmpty();

        (await DeviceAsync(db, twin.Id)).Rename("Lamp", Now.AddMinutes(2));
        (await ReconciledAsync(db)).Should().ContainSingle();
        await db.LogicalDevices.Where(device => device.Id == twin.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(device => device.RetiredAtUtc, Now.AddMinutes(3)));
        (await ReconciledAsync(db)).Should().BeEmpty("a retired device is not addressable");
    }

    [Fact]
    public async Task A_merge_that_takes_the_name_away_raises_the_alert()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = SeedUser(db);
        var target = AddDevice(db, "Target");
        var absorbed = AddDevice(db, "Absorbed");
        AddExpression(db, userId, "lit", "${device.Absorbed.light.isOn}");
        (await ReconciledAsync(db)).Should().BeEmpty();

        await Merger(db, userId).MergeAsync(target.Id, absorbed.Id);

        (await ReconciledAsync(db)).Should().ContainSingle().Which.Message.Should().Contain("no device is named 'Absorbed'");
    }

    [Fact]
    public async Task A_removed_or_renamed_referenced_helper_raises_the_alert_and_editing_or_deleting_the_reader_clears_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = SeedUser(db);
        var porch = AddDevice(db, "Porch");
        var standalone = AddHelper(db, userId, "vacation");
        AddHelper(db, userId, "armed", porch.Id);
        var reader = AddExpression(db, userId, "both", "${helper.vacation} && ${helper.Porch.armed}");
        (await ReconciledAsync(db)).Should().BeEmpty();

        (await DeviceAsync(db, porch.Id)).Rename("Veranda", Now.AddMinutes(1));
        (await ReconciledAsync(db)).Should().ContainSingle().Which.Message
            .Should().Contain("no helper 'armed' of a device named 'Porch' exists").And.NotContain("vacation");

        await db.Helpers.Where(helper => helper.Id == standalone.Id).ExecuteDeleteAsync();
        (await ReconciledAsync(db)).Should().ContainSingle().Which.Message
            .Should().Contain("no helper is named 'vacation'").And.Contain("'armed'");

        await db.HelperExpressionDependencies.Where(row => row.HelperId == reader.Id).ExecuteDeleteAsync();
        AddDependencies(db, reader.Id, "${helper.Veranda.armed}");
        (await ReconciledAsync(db)).Should().BeEmpty();

        (await DeviceAsync(db, porch.Id)).Rename("Porch", Now.AddMinutes(2));
        (await ReconciledAsync(db)).Should().ContainSingle();
        await db.Helpers.Where(helper => helper.Id == reader.Id).ExecuteDeleteAsync();
        (await ReconciledAsync(db)).Should().BeEmpty("a deleted helper has nothing left to report");
    }

    [Fact]
    public async Task A_reference_by_id_outlives_a_rename_and_names_what_it_lost()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = SeedUser(db);
        var kitchen = AddDevice(db, "Kitchen");
        var armed = AddHelper(db, userId, "armed", kitchen.Id);
        AddExpression(db, userId, "warm", $"${{device.{kitchen.Id:N}.light.isOn}} && ${{helper.{armed.Id:N}}}");
        (await ReconciledAsync(db)).Should().BeEmpty();

        (await DeviceAsync(db, kitchen.Id)).Rename("Pantry", Now.AddMinutes(1));
        (await ReconciledAsync(db)).Should().BeEmpty();

        await db.LogicalDevices.Where(device => device.Id == kitchen.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(device => device.RetiredAtUtc, Now.AddMinutes(2)));
        (await ReconciledAsync(db)).Should().ContainSingle().Which.Message
            .Should().Contain("the device 'Pantry', read by its id, no longer exists")
            .And.Contain("the helper 'armed', read by its id, belongs to a device that no longer exists")
            .And.NotContain(kitchen.Id.ToString("N"));

        await db.Helpers.Where(helper => helper.Id == armed.Id).ExecuteDeleteAsync();
        await db.LogicalDevices.Where(device => device.Id == kitchen.Id).ExecuteDeleteAsync();
        (await ReconciledAsync(db)).Should().ContainSingle().Which.Message
            .Should().Contain("a device read by its id no longer exists").And.Contain("a helper read by its id no longer exists");
    }

    private static LogicalDeviceService Merger(ReeveDbContext db, Guid userId)
    {
        var currentUser = Substitute.For<ICurrentUserAccessor>();
        currentUser.UserId.Returns(userId);
        currentUser.Principal.Returns((ClaimsPrincipal?)null);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(call => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)call[1], true, true, "RolePermissions", null)));
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(["devices.view", "devices.control", "devices.manage"]));
        return new LogicalDeviceService(db, Substitute.For<IDeviceModelGate>(), Substitute.For<IDeviceModelJobSignal>(), new TestClock(Now),
            new NoOpLogicalDeviceRealtimeNotifier(), NullLogger<LogicalDeviceService>.Instance, currentUser, authorization,
            Substitute.For<IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Substitute.For<ISourceRemovalNotifier>(), GateTestKit.Drafts(db), new FakeLiveDeviceStates(),
            new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(db), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>());
    }
}
