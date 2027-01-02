using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.Helpers;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class StoreExpressionDeviceIdsMigrationTests
{
    private const string BeforeMigration = "20270101223722_AddBusinessEvents";

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly Guid userId = Guid.NewGuid();

    [Fact]
    public async Task A_name_that_one_live_device_has_becomes_its_id_and_every_other_name_stays()
    {
        await using var db = await PreviousAsync(nameof(A_name_that_one_live_device_has_becomes_its_id_and_every_other_name_stays));
        var lamp = Device(db, "Lamp");
        var longer = Device(db, "Lamp two");
        Device(db, "Bob's lamp");
        Device(db, "Twin");
        Device(db, "Twin");
        Device(db, "Gone", retired: true);
        var returned = Device(db, "Returned");
        Device(db, "Returned", retired: true);
        var armed = AttachedHelper(db, "armed", lamp);
        var unique = db.AddExpressionHelper(userId,
            "${device.Lamp.light.isOn} && jsonPath(${deviceRaw.Lamp}, \"$.device.Lamp.\", \"Boolean\") && ${device.Returned.light.isOn}", Now);
        var longest = db.AddExpressionHelper(userId, "${device.Lamp two.light.isOn} || ${device.Lamp.light.isOn}", Now);
        var shared = db.AddExpressionHelper(userId, "${device.Twin.light.isOn}", Now);
        var nobody = db.AddExpressionHelper(userId, "${device.Nowhere.light.isOn}", Now);
        var retired = db.AddExpressionHelper(userId, "${device.Gone.light.isOn}", Now);
        var ofDevice = db.AddExpressionHelper(userId, "${helper.Lamp.armed} && ${helper.Lamp.missing}", Now);
        var both = db.AddExpressionHelper(userId, $"${{device.Lamp.light.isOn}} && ${{device.{lamp:N}.light.isOn}}", Now);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();

        await ShouldReadAsync(db, unique,
            $"${{device.{lamp:N}.light.isOn}} && jsonPath(${{deviceRaw.{lamp:N}}}, \"$.device.Lamp.\", \"Boolean\") && ${{device.{returned:N}.light.isOn}}",
            $"device:{lamp:N}:light:isOn", $"deviceRaw:{lamp:N}", $"device:{returned:N}:light:isOn");
        await ShouldReadAsync(db, longest, $"${{device.{longer:N}.light.isOn}} || ${{device.{lamp:N}.light.isOn}}",
            $"device:{longer:N}:light:isOn", $"device:{lamp:N}:light:isOn");
        await ShouldReadAsync(db, shared, "${device.Twin.light.isOn}", "device:Twin:light:isOn");
        await ShouldReadAsync(db, nobody, "${device.Nowhere.light.isOn}", "device:Nowhere:light:isOn");
        await ShouldReadAsync(db, retired, "${device.Gone.light.isOn}", "device:Gone:light:isOn");
        await ShouldReadAsync(db, ofDevice, $"${{helper.{armed:N}}} && ${{helper.Lamp.missing}}",
            $"helper:{armed:N}", "helper:Lamp:missing");
        await ShouldReadAsync(db, both, $"${{device.{lamp:N}.light.isOn}} && ${{device.{lamp:N}.light.isOn}}",
            $"device:{lamp:N}:light:isOn");
    }

    private static async Task ShouldReadAsync(ReeveDbContext db, Guid helper, string body, params string[] keys)
    {
        var stored = await db.ReadExpressionAsync(helper);
        stored.Body.Should().Be(body);
        stored.Keys.Should().BeEquivalentTo(keys);
    }

    private static Guid Device(ReeveDbContext db, string name, bool retired = false)
    {
        var id = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, id, $"ext-{id:N}", name, "Light", null, DeviceAvailability.Online, Now);
        if (retired)
            db.Entry(device).Property(row => row.RetiredAtUtc).CurrentValue = Now;
        return id;
    }

    private Guid AttachedHelper(ReeveDbContext db, string name, Guid device)
    {
        var id = Guid.NewGuid();
        db.Helpers.Add(new Helper(id, HelperType.Boolean, name, name, "false", "{}", device, userId, Now));
        return id;
    }

    private async Task<ReeveDbContext> PreviousAsync(string database)
    {
        var db = await TestDbContextFactory.CreateAsync(database, ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>()
            .MigrateAsync(BeforeMigration, TestContext.Current.CancellationToken);
        await db.SeedUserAsync(userId);
        return db;
    }
}
