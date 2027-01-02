using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Geofences.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows.Reconciling;
using Reeve.Tests.Shared.Fakes;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class AutomationNamesFromMemoryTests : IAsyncDisposable
{
    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options);
    private readonly SettableConfigView<WorkflowDefinitionState> workflows = new();
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid workflowId = Guid.NewGuid();

    public ValueTask DisposeAsync() => db.DisposeAsync();

    [Fact]
    public async Task A_change_of_a_workflow_reaches_the_name_the_list_of_automations_answers_with()
    {
        db.Automations.Add(new Automation(Guid.NewGuid(), "Auto", null, workflowId, null, true, false, userId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        var sut = Service();

        Hold("Night lights");
        (await sut.GetAutomationsAsync(userId)).Single().WorkflowName.Should().Be("Night lights");

        Hold("Evening lights");
        (await sut.GetAutomationsAsync(userId)).Single().WorkflowName.Should().Be("Evening lights");
    }

    private void Hold(string name) => workflows.Set(WorkflowDefinitionState.Build(
        [new WorkflowRow(workflowId, name, userId, Guid.NewGuid(), null, null, null, WorkflowMode.Single, 1, 0, default)], []));

    private AutomationService Service()
    {
        var workflowDb = WorkflowContextForTests.SharingStoreWith(db);
        var held = new HeldObjects(
            StoredViews.Devices(db),
            new SettableConfigView<HelperState>(),
            new SettableConfigView<GeofenceState>(),
            workflows);
        var protector = new TriggerConfigProtector(
            new EphemeralDataProtectionProvider(), NullLogger<TriggerConfigProtector>.Instance, new KnownSecretRegistry());
        return new AutomationService(
            db,
            Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.HomeConfig>>(), workflowDb,
            new TestClock(DateTimeOffset.UtcNow), protector, new TriggerStateConditionRegistry([]), Substitute.For<IObjectFindings>(),
            Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), auditWriter: Substitute.For<Reeve.Application.Auditing.IAuditWriter>(),
            machineRuns: Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>(), held: held);
    }
}
