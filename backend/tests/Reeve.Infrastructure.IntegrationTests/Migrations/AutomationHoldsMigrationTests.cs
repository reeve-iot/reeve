using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class AutomationHoldsMigrationTests
{
    private const string BeforeMigration = "20261231184313_MarkWholeSupplyMeters";

    private const string Model = AutomationDisabledReasons.DeviceModel;
    private const string Removed = AutomationDisabledReasons.DeviceRemoved;
    private const string Inputs = AutomationDisabledReasons.WorkflowInputsChanged;
    private const string Baseline = """[{"name":"Room","type":"String"}]""";

    private static readonly DateTimeOffset Updated = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset StoppedByModel = Updated.AddHours(-3);

    private sealed record Old(
        string Name,
        bool IsEnabled,
        string? DisabledReason = null,
        string? DisabledDetail = null,
        DateTimeOffset? ModelDisabledAtUtc = null,
        bool ModelResumeEligible = false,
        string? InputsBaselineJson = null)
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    private sealed record Hold(string Name, string Reason, string? Detail, DateTimeOffset PlacedAtUtc, string? InputsBaselineJson);

    private sealed record Switch(string Name, bool IsEnabled);

    private sealed record OldColumns(
        string Name,
        bool IsEnabled,
        string? DisabledReason,
        string? DisabledDetail,
        DateTimeOffset? ModelDisabledAtUtc,
        bool ModelResumeEligible,
        bool? EnabledBeforeModelDisable,
        string? InputsBaselineJson);

    private static readonly Old[] Rows =
    [
        new("a enabled", true),
        new("b lost a function, to resume", false, Model, "Missing feature.", StoppedByModel, ModelResumeEligible: true),
        new("c lost a function, not to resume", false, Model, "Missing feature.", StoppedByModel),
        new("d switched off before it lost a function", false, ModelDisabledAtUtc: StoppedByModel),
        new("e1 removed device", false, Removed, "Device 'Hall lamp' was removed."),
        new("e2 changed inputs", false, Inputs, "Set Room.", InputsBaselineJson: Baseline),
        new("e3 removed device after a lost function", false, Removed, "Device 'Hall lamp' was removed.", StoppedByModel),
        new("f switched off", false),
    ];

    private static readonly Switch[] ExpectedSwitches =
    [
        new("a enabled", true),
        new("b lost a function, to resume", true),
        new("c lost a function, not to resume", false),
        new("d switched off before it lost a function", false),
        new("e1 removed device", true),
        new("e2 changed inputs", true),
        new("e3 removed device after a lost function", true),
        new("f switched off", false),
    ];

    private static readonly Hold[] ExpectedHolds =
    [
        new("b lost a function, to resume", Model, "Missing feature.", StoppedByModel, null),
        new("c lost a function, not to resume", Model, "Missing feature.", StoppedByModel, null),
        new("d switched off before it lost a function", Model, null, StoppedByModel, null),
        new("e1 removed device", Removed, "Device 'Hall lamp' was removed.", Updated, null),
        new("e2 changed inputs", Inputs, "Set Room.", Updated, Baseline),
        new("e3 removed device after a lost function", Model, null, StoppedByModel, null),
        new("e3 removed device after a lost function", Removed, "Device 'Hall lamp' was removed.", Updated, null),
    ];

    [Fact]
    public async Task Every_old_way_of_being_stopped_becomes_a_switch_and_holds()
    {
        await using var db = await MigratedToBeforeAsync(nameof(Every_old_way_of_being_stopped_becomes_a_switch_and_holds));
        await InsertOldAsync(db, Rows);

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);

        (await SwitchesAsync(db)).Should().BeEquivalentTo(ExpectedSwitches);
        (await HoldsAsync(db)).Should().BeEquivalentTo(ExpectedHolds);
    }

    [Fact]
    public async Task Going_down_gives_the_old_columns_back_and_going_up_again_gives_the_same_holds()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var db = await MigratedToBeforeAsync(
            nameof(Going_down_gives_the_old_columns_back_and_going_up_again_gives_the_same_holds));
        await InsertOldAsync(db, Rows);
        await db.Database.MigrateAsync(cancellation);

        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration, cancellation);

        var down = await db.Database.SqlQueryRaw<OldColumns>(
            """
            SELECT "Name", "IsEnabled", "DisabledReason", "DisabledDetail", "ModelDisabledAtUtc", "ModelResumeEligible",
                "EnabledBeforeModelDisable", "InputsBaselineJson"
            FROM automation.automations
            """).ToListAsync(cancellation);
        down.Should().BeEquivalentTo(
        [
            new OldColumns("a enabled", true, null, null, null, false, null, null),
            new OldColumns("b lost a function, to resume", false, Model, "Missing feature.", StoppedByModel, true, true, null),
            new OldColumns("c lost a function, not to resume", false, Model, "Missing feature.", StoppedByModel, false, false, null),
            new OldColumns("d switched off before it lost a function", false, null, null, StoppedByModel, false, false, null),
            new OldColumns("e1 removed device", false, Removed, "Device 'Hall lamp' was removed.", null, false, null, null),
            new OldColumns("e2 changed inputs", false, Inputs, "Set Room.", null, false, null, Baseline),
            new OldColumns("e3 removed device after a lost function", false, Removed, "Device 'Hall lamp' was removed.",
                StoppedByModel, false, false, null),
            new OldColumns("f switched off", false, null, null, null, false, null, null),
        ]);

        await db.Database.MigrateAsync(cancellation);

        (await SwitchesAsync(db)).Should().BeEquivalentTo(ExpectedSwitches);
        (await HoldsAsync(db)).Should().BeEquivalentTo(ExpectedHolds);
    }

    [Fact]
    public async Task The_first_sweep_adds_the_hold_for_a_lost_function_that_a_second_reason_had_replaced()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var db = await MigratedToBeforeAsync(
            nameof(The_first_sweep_adds_the_hold_for_a_lost_function_that_a_second_reason_had_replaced));
        var row = new Old("g overlap", false, Removed, "Device 'Hall lamp' was removed.");
        await InsertOldAsync(db, [row]);
        await db.Database.MigrateAsync(cancellation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), row.Id, BuiltInTriggerTypes.StateChange,
            $$"""{"deviceId":"{{Guid.NewGuid()}}"}""", true, Updated));
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        db.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), device, "automation", row.Id, "trigger:one",
            "device.capability.missing", "Missing feature.", FindingSeverity.Error, null, Updated));
        await db.SaveChangesAsync(cancellation);
        var sweep = new AutomationHoldSweep(db, Substitute.For<IDeviceModelAlerts>(),
            new FakeConfigView<DeviceState>(DeviceState.Load([])), new TestClock(Updated.AddHours(1)));

        await sweep.RunAsync(cancellation);

        var holds = await HoldsAsync(db);
        holds.Select(hold => hold.Reason).Should().BeEquivalentTo([Model, Removed]);
        holds.Single(hold => hold.Reason == Model).Detail.Should().Be("Missing feature.");
        (await SwitchesAsync(db)).Should().BeEquivalentTo([new Switch("g overlap", true)]);
    }

    private static async Task<ReeveDbContext> MigratedToBeforeAsync(string database)
    {
        var db = await TestDbContextFactory.CreateAsync(database, ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>()
            .MigrateAsync(BeforeMigration, TestContext.Current.CancellationToken);
        return db;
    }

    private static async Task InsertOldAsync(ReeveDbContext db, IReadOnlyCollection<Old> rows)
    {
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Wf", null, "{}", null, null, true, userId, Updated, null);
        await db.SeedWorkflowAsync(workflow);
        foreach (var row in rows)
            await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO automation.automations ("Id", "Name", "WorkflowId", "IsEnabled", "IsDebugMode", "CreatedByUserId",
                    "CreatedAtUtc", "UpdatedAtUtc", "DisabledReason", "DisabledDetail", "ModelDisabledAtUtc", "ModelResumeEligible",
                    "InputsBaselineJson")
                VALUES ({row.Id}, {row.Name}, {workflow.Id}, {row.IsEnabled}, FALSE, {userId}, {Updated}, {Updated},
                    CAST({row.DisabledReason} AS text), CAST({row.DisabledDetail} AS text),
                    CAST({row.ModelDisabledAtUtc} AS timestamptz), {row.ModelResumeEligible}, CAST({row.InputsBaselineJson} AS text))
                """, TestContext.Current.CancellationToken));
    }

    private static Task<List<Switch>> SwitchesAsync(ReeveDbContext db) =>
        db.Automations.AsNoTracking().Select(automation => new Switch(automation.Name, automation.IsEnabled))
            .ToListAsync(TestContext.Current.CancellationToken);

    private static async Task<List<Hold>> HoldsAsync(ReeveDbContext db) =>
        await db.AutomationHolds.AsNoTracking()
            .Join(db.Automations, hold => hold.AutomationId, automation => automation.Id,
                (hold, automation) => new Hold(automation.Name, hold.Reason, hold.Detail, hold.PlacedAtUtc, hold.InputsBaselineJson))
            .ToListAsync(TestContext.Current.CancellationToken);
}
