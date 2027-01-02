using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Helpers;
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
        return new HelperReferenceAlerts(db, new EfAlertRegistry(db),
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
    public async Task A_device_name_left_in_an_expression_is_reported_once_until_it_is_pointed_at_the_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = SeedUser(db);
        var kitchen = AddDevice(db, "Kitchen");
        var reader = AddExpression(db, userId, "warm", "${device.Kitchen.light.isOn}");

        var raised = (await ReconciledAsync(db)).Should().ContainSingle().Subject;
        raised.Message.Should().Contain("'warm'").And.Contain("names the device 'Kitchen'").And.Contain("point it at the device again");
        var again = (await ReconciledAsync(db)).Should().ContainSingle().Subject;
        again.OccurrenceCount.Should().Be(raised.OccurrenceCount, "an unchanged problem is not raised again");

        await db.HelperExpressionDependencies.Where(row => row.HelperId == reader.Id).ExecuteDeleteAsync();
        AddDependencies(db, reader.Id, $"${{device.{kitchen.Id:N}.light.isOn}}");
        (await ReconciledAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_removed_or_renamed_referenced_helper_raises_the_alert_and_deleting_the_reader_clears_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = SeedUser(db);
        var porch = AddDevice(db, "Porch");
        var standalone = AddHelper(db, userId, "vacation");
        AddHelper(db, userId, "armed", porch.Id);
        var reader = AddExpression(db, userId, "both", "${helper.vacation} && ${helper.Porch.armed}");
        (await ReconciledAsync(db)).Should().ContainSingle().Which.Message
            .Should().Contain("names the device 'Porch' to reach its helper 'armed'").And.NotContain("vacation");

        await db.Helpers.Where(helper => helper.Id == standalone.Id).ExecuteDeleteAsync();
        (await ReconciledAsync(db)).Should().ContainSingle().Which.Message
            .Should().Contain("no helper is named 'vacation'").And.Contain("'armed'");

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
}
