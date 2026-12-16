using AwesomeAssertions;
using Reeve.Infrastructure.Configuration.Managed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Xunit;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowServiceGetWorkflowsTests : IDisposable
{
    private readonly ReeveDbContext _db;
    private readonly WorkflowService _sut;
    private readonly DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly Guid _userId = Guid.NewGuid();
    private readonly List<string> _capturedQueries = [];

    public WorkflowServiceGetWorkflowsTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        _db = new ReeveDbContext(options);

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_now);

        var auditWriter = Substitute.For<IAuditWriter>();

        var blocks = new WorkflowBlockRegistry([], [], true);
        _sut = new WorkflowService(_db, _db.WorkflowStore(), WorkflowContextForTests.EditorFor(_db, blocks), WorkflowContextForTests.CatalogOver(_db, blocks), clock, blocks, new TriggerPluginRegistry([], []), auditWriter, modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
    }

    public void Dispose() => _db.Dispose();

    private async Task<(Workflow workflow, WorkflowVersion version)> SeedWorkflowAsync(string name)
    {
        var user = new User(_userId, $"user_{_userId:N}", "Test", null, UserStatus.Active, false);
        if (!_db.Users.Any(u => u.Id == _userId))
        {
            _db.Users.Add(user);
            await _db.SaveChangesAsync();
        }

        var wf = SeededWorkflow.New(Guid.NewGuid(), name, null, "{}", null, null, true, _userId, _now, null);
#pragma warning disable CS0618
        var ver = new WorkflowVersion(Guid.NewGuid(), wf.Id, 1, wf.SeededDefinition(),
            wf.SeededInputParameters(), wf.SeededOutputParameters(),
#pragma warning restore CS0618
            _userId, _now, isPublished: true, publishedAtUtc: _now);

        _db.WorkflowStore().Workflows.Add(wf);
        await _db.SaveBothAsync();
        wf.SetCurrentVersion(ver, _now);
        _db.WorkflowStore().WorkflowVersions.Add(ver);
        await _db.SaveBothAsync();
        return (wf, ver);
    }

    private async Task<Workflow> SeedWorkflowWithParamsAsync(
        string name, string? inputParametersJson, string? outputParametersJson)
    {
        var user = new User(_userId, $"user_{_userId:N}", "Test", null, UserStatus.Active, false);
        if (!_db.Users.Any(u => u.Id == _userId))
        {
            _db.Users.Add(user);
            await _db.SaveChangesAsync();
        }

        var wf = SeededWorkflow.New(Guid.NewGuid(), name, null, "{}", null, null, true, _userId, _now, null);
        var ver = new WorkflowVersion(Guid.NewGuid(), wf.Id, 1, "{}",
            inputParametersJson, outputParametersJson,
            _userId, _now, isPublished: true, publishedAtUtc: _now);

        _db.WorkflowStore().Workflows.Add(wf);
        await _db.SaveBothAsync();
        wf.SetCurrentVersion(ver, _now);
        _db.WorkflowStore().WorkflowVersions.Add(ver);
        await _db.SaveBothAsync();
        return wf;
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("[]", false)]
    [InlineData("[{\"name\":\"state\",\"displayName\":\"State\",\"type\":\"boolean\",\"isRequired\":true}]", true)]
    [InlineData("{oops", false)]
    public async Task GetWorkflowsAsync_HasInputParameters_ReflectsNonEmptyArray(
        string? inputParametersJson, bool expected)
    {
        var wf = await SeedWorkflowWithParamsAsync("InParams", inputParametersJson, null);

        var result = await _sut.GetWorkflowsAsync(_userId);

        result.Single(w => w.Id == wf.Id).HasInputParameters.Should().Be(expected);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("[]", false)]
    [InlineData("[{\"name\":\"result\",\"displayName\":\"Result\",\"type\":\"boolean\",\"isRequired\":false}]", true)]
    [InlineData("{oops", false)]
    public async Task GetWorkflowsAsync_HasOutputParameters_ReflectsNonEmptyArray(
        string? outputParametersJson, bool expected)
    {
        var wf = await SeedWorkflowWithParamsAsync("OutParams", null, outputParametersJson);

        var result = await _sut.GetWorkflowsAsync(_userId);

        result.Single(w => w.Id == wf.Id).HasOutputParameters.Should().Be(expected);
    }

    private WorkflowExecutionLog SeedExecution(Guid workflowId, Guid versionId,
        WorkflowExecutionStatus status, DateTimeOffset startedAt)
    {
        var log = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflowId, versionId, null, status, startedAt);
        _db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        _db.SaveBoth();
        return log;
    }

    [Fact]
    public async Task GetWorkflowsAsync_NoExecutions_ReturnsZeroCountAndNullLastExecution()
    {
        var (wf, _) = await SeedWorkflowAsync("Alpha");

        var result = await _sut.GetWorkflowsAsync(_userId);

        result.Should().HaveCount(1);
        var summary = result.Single();
        summary.ExecutionCount.Should().Be(0);
        summary.LastExecutedAtUtc.Should().BeNull();
        summary.LastExecutionStatus.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkflowsAsync_WithExecutions_ReturnsCorrectCountAndLatestExecution()
    {
        var (wf, ver) = await SeedWorkflowAsync("Beta");
        var earlier = _now.AddMinutes(-5);
        var later = _now.AddMinutes(-1);

        SeedExecution(wf.Id, ver.Id, WorkflowExecutionStatus.Succeeded, earlier);
        SeedExecution(wf.Id, ver.Id, WorkflowExecutionStatus.Failed, later);

        var result = await _sut.GetWorkflowsAsync(_userId);

        var summary = result.Single();
        summary.ExecutionCount.Should().Be(2);
        summary.LastExecutedAtUtc.Should().Be(later);
        summary.LastExecutionStatus.Should().Be(WorkflowExecutionStatus.Failed.ToString());
    }

    [Fact]
    public async Task GetWorkflowsAsync_MultipleWorkflows_EachGetsIndependentStats()
    {
        var (wf1, ver1) = await SeedWorkflowAsync("Workflow1");
        var (wf2, ver2) = await SeedWorkflowAsync("Workflow2");
        var (wf3, _) = await SeedWorkflowAsync("Workflow3");

        SeedExecution(wf1.Id, ver1.Id, WorkflowExecutionStatus.Succeeded, _now.AddHours(-3));
        SeedExecution(wf1.Id, ver1.Id, WorkflowExecutionStatus.Succeeded, _now.AddHours(-1));
        SeedExecution(wf2.Id, ver2.Id, WorkflowExecutionStatus.Failed, _now.AddHours(-2));

        var result = await _sut.GetWorkflowsAsync(_userId);

        result.Should().HaveCount(3);

        var s1 = result.Single(w => w.Id == wf1.Id);
        s1.ExecutionCount.Should().Be(2);
        s1.LastExecutionStatus.Should().Be("Succeeded");

        var s2 = result.Single(w => w.Id == wf2.Id);
        s2.ExecutionCount.Should().Be(1);
        s2.LastExecutionStatus.Should().Be("Failed");

        var s3 = result.Single(w => w.Id == wf3.Id);
        s3.ExecutionCount.Should().Be(0);
        s3.LastExecutedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkflowsAsync_TenWorkflowsWithExecutions_AllSummariesPopulatedCorrectly()
    {
        const int workflowCount = 10;
        var seeded = new List<(Workflow wf, WorkflowVersion ver)>();

        for (var i = 0; i < workflowCount; i++)
        {
            seeded.Add(await SeedWorkflowAsync($"Wf{i:D2}"));
        }

        for (var i = 0; i < workflowCount; i++)
        {
            var (wf, ver) = seeded[i];
            for (var j = 0; j <= i; j++)
            {
                SeedExecution(wf.Id, ver.Id, WorkflowExecutionStatus.Succeeded, _now.AddMinutes(-j - 1));
            }
        }

        var result = await _sut.GetWorkflowsAsync(_userId);

        result.Should().HaveCount(workflowCount);
        for (var i = 0; i < workflowCount; i++)
        {
            var (wf, _) = seeded[i];
            var summary = result.Single(w => w.Id == wf.Id);
            summary.ExecutionCount.Should().Be(i + 1, because: $"workflow {i} should have {i + 1} executions");
        }
    }
}
