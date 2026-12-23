using System.Net.Http;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Contracts.Automations;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Helpers;
using Reeve.Application.Household;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using IAppSceneService = Reeve.Application.Scenes.ISceneService;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using IDeviceService = Reeve.Application.Devices.IDeviceService;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.Tests;

public sealed class ScriptHostServicesTests
{
    private readonly Guid _ownerUserId = Guid.NewGuid();
    private readonly Guid _executionId = Guid.NewGuid();
    private readonly ILogger _logger = Substitute.For<ILogger>();
    private readonly IDeviceService _deviceService = Substitute.For<IDeviceService>();
    private readonly IAppSceneService _sceneService = Substitute.For<IAppSceneService>();
    private readonly IWorkflowService _workflowService = Substitute.For<IWorkflowService>();
    private readonly IWorkflowEngine _workflowEngine = Substitute.For<IWorkflowEngine>();
    private readonly IHelperService _helperService = Substitute.For<IHelperService>();
    private readonly IAutomationNotificationService _notificationService = Substitute.For<IAutomationNotificationService>();
    private readonly IHouseholdService _householdService = Substitute.For<IHouseholdService>();
    private readonly MutableTestClock _clock = new() { UtcNow = new DateTimeOffset(2026, 6, 16, 23, 0, 0, TimeSpan.Zero) };
    private readonly ServiceProvider _provider;
    private readonly ScriptHostServices _sut;

    public ScriptHostServicesTests()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _deviceService);
        services.AddScoped(_ => _sceneService);
        services.AddScoped(_ => _workflowService);
        services.AddScoped(_ => _workflowEngine);
        services.AddSingleton(TestWorkflowEnabledGate.AllEnabled);
        services.AddScoped(_ => _helperService);
        services.AddScoped(_ => _notificationService);
        services.AddScoped(_ => _householdService);
        services.AddSingleton<ISystemClock>(_clock);
        services.AddHttpClient(PluginHttpClientNames.GuardedEgress);
        services.AddHttpClient(string.Empty);
        _provider = services.BuildServiceProvider();

        _sut = new ScriptHostServices(
            _ownerUserId,
            _executionId,
            _logger,
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<IHttpClientFactory>(),
            cancellationToken: CancellationToken.None);
    }

    [Fact]
    public void Identity_IsCapturedAtConstruction()
    {
        _sut.OwnerUserId.Should().Be(_ownerUserId);
        _sut.ExecutionId.Should().Be(_executionId);
        _sut.Logger.Should().BeSameAs(_logger);
    }

    [Fact]
    public async Task ControlDeviceAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var deviceId = Guid.NewGuid();
        var command = new CanonicalDeviceCommandRequest(DeviceType.Light, new[] { DeviceCommandValue.Toggle("light.isOn", true) });
        var expected = MakeCommandResponse(deviceId);
        _deviceService
            .SendCanonicalCommandAsync(_ownerUserId, deviceId, command, Arg.Any<CancellationToken>())
            .Returns(expected);

        var result = await _sut.ControlDeviceAsync(deviceId, command);

        result.Should().BeEquivalentTo(PluginFacadeRecordMapper.ToRecord(expected));
        await _deviceService.Received(1).SendCanonicalCommandAsync(_ownerUserId, deviceId, command, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetRawPropertiesAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var deviceId = Guid.NewGuid();
        var props = new Dictionary<string, JsonElement>
        {
            ["foo"] = JsonElement.Parse("true")
        };
        var expected = MakeCommandResponse(deviceId);
        _deviceService
            .SetRawPropertiesAsync(_ownerUserId, deviceId, props, Arg.Any<CancellationToken>())
            .Returns(expected);

        var result = await _sut.SetRawPropertiesAsync(deviceId, props);

        result.Should().BeEquivalentTo(PluginFacadeRecordMapper.ToRecord(expected));
        await _deviceService.Received(1).SetRawPropertiesAsync(_ownerUserId, deviceId, props, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetDeviceAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var deviceId = Guid.NewGuid();
        var expected = MakeDetailResponse(deviceId);
        _deviceService
            .GetTypedDeviceAsync(_ownerUserId, deviceId, Arg.Any<CancellationToken>())
            .Returns(expected);

        var result = await _sut.GetDeviceAsync(deviceId);

        result.Should().BeEquivalentTo(PluginFacadeRecordMapper.ToRecord(expected));
        await _deviceService.Received(1).GetTypedDeviceAsync(_ownerUserId, deviceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListDevicesAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var expected = Array.Empty<TypedDeviceSummaryResponse>();
        _deviceService
            .GetTypedDevicesAsync(_ownerUserId, Arg.Any<CancellationToken>())
            .Returns(expected);

        var result = await _sut.ListDevicesAsync();

        result.Should().BeEquivalentTo(expected.ToRecords());
        await _deviceService.Received(1).GetTypedDevicesAsync(_ownerUserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetDevicesAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var deviceIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var expected = Array.Empty<TypedDeviceDetailResponse>();
        _deviceService
            .GetTypedDevicesBulkAsync(_ownerUserId, deviceIds, Arg.Any<CancellationToken>())
            .Returns(expected);

        var result = await _sut.GetDevicesAsync(deviceIds);

        result.Should().BeEquivalentTo(expected.ToRecords());
        await _deviceService.Received(1).GetTypedDevicesBulkAsync(_ownerUserId, deviceIds, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetDeviceHistoryAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var deviceId = Guid.NewGuid();
        var query = new Reeve.Contracts.Devices.DeviceHistoryFilter { MetricName = "temperature", Limit = 25 };
        var expected = new DeviceHistoryResponse(
            deviceId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            Array.Empty<DeviceTelemetrySampleResponse>(), Array.Empty<DeviceStateEventResponse>());
        _deviceService
            .GetDeviceHistoryAsync(_ownerUserId, deviceId, Arg.Is<DeviceHistoryQuery>(value => value.MetricName == query.MetricName && value.Limit == query.Limit), Arg.Any<CancellationToken>())
            .Returns(expected);

        var result = await _sut.GetDeviceHistoryAsync(deviceId, query);

        result.Should().BeEquivalentTo(PluginFacadeRecordMapper.ToRecord(expected));
        await _deviceService.Received(1).GetDeviceHistoryAsync(_ownerUserId, deviceId, Arg.Is<DeviceHistoryQuery>(value => value.MetricName == query.MetricName && value.Limit == query.Limit), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void CreateHttpClient_ByDefault_ReturnsGuardedPooledClient()
    {
        var client = _sut.CreateHttpClient();

        client.Should().NotBeNull();
    }

    [Fact]
    public void CreateHttpClient_AppliesTimeout()
    {
        var timeout = TimeSpan.FromSeconds(7);

        var client = _sut.CreateHttpClient(new ScriptHttpClientOptions { Timeout = timeout });

        client.Timeout.Should().Be(timeout);
    }

    [Fact]
    public void Time_ReflectsHostClock_NotWallClock()
    {
        _sut.Time.GetUtcNow().Should().Be(_clock.UtcNow);
        _sut.Time.GetUtcNow().Hour.Should().Be(23);

        _clock.UtcNow = new DateTimeOffset(2026, 6, 16, 14, 0, 0, TimeSpan.Zero);
        _sut.Time.GetUtcNow().Hour.Should().Be(14, "the provider reads the live clock value on every call");
    }

    private sealed class MutableTestClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }

    [Fact]
    public void CreateHttpClient_WithGuardDisabled_ReturnsClient()
    {
        var client = _sut.CreateHttpClient(new ScriptHttpClientOptions { GuardEgress = false });

        client.Should().NotBeNull();
    }

    [Fact]
    public async Task ActivateSceneAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var sceneId = Guid.NewGuid();
        var expected = new SceneActivationResult(3, Array.Empty<SkippedSceneAction>());
        _sceneService.ActivateSceneAsync(_ownerUserId, sceneId, Arg.Any<CancellationToken>()).Returns(expected);

        var result = await _sut.ActivateSceneAsync(sceneId);

        result.Should().BeEquivalentTo(PluginFacadeRecordMapper.ToRecord(expected));
        await _sceneService.Received(1).ActivateSceneAsync(_ownerUserId, sceneId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetScenesAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var expected = Array.Empty<SceneSummaryResponse>();
        _sceneService.GetScenesAsync(_ownerUserId, Arg.Any<CancellationToken>()).Returns(expected);

        var result = await _sut.GetScenesAsync();

        result.Should().BeEquivalentTo(expected.ToRecords());
        await _sceneService.Received(1).GetScenesAsync(_ownerUserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetSceneAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var sceneId = Guid.NewGuid();
        var expected = MakeSceneResponse(sceneId);
        _sceneService.GetSceneAsync(_ownerUserId, sceneId, Arg.Any<CancellationToken>()).Returns(expected);

        var result = await _sut.GetSceneAsync(sceneId);

        result.Should().BeEquivalentTo(PluginFacadeRecordMapper.ToRecord(expected));
        await _sceneService.Received(1).GetSceneAsync(_ownerUserId, sceneId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListWorkflowsAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var expected = Array.Empty<WorkflowSummaryResponse>();
        _workflowService.GetWorkflowsAsync(_ownerUserId, Arg.Any<CancellationToken>()).Returns(expected);

        var result = await _sut.ListWorkflowsAsync();

        result.Should().BeSameAs(expected);
        await _workflowService.Received(1).GetWorkflowsAsync(_ownerUserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetWorkflowAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var workflowId = Guid.NewGuid();
        var expected = MakeWorkflowResponse(workflowId);
        _workflowService.GetWorkflowAsync(_ownerUserId, workflowId, Arg.Any<CancellationToken>()).Returns(expected);

        var result = await _sut.GetWorkflowAsync(workflowId);

        result.Should().BeSameAs(expected);
        await _workflowService.Received(1).GetWorkflowAsync(_ownerUserId, workflowId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TriggerWorkflowAsync_WhenOwned_CallsEngineOnce_WithDebugOff_AndForwardsInputs()
    {
        var workflowId = Guid.NewGuid();
        var inputs = new Dictionary<string, object?> { ["x"] = 42 };
        var engineOutput = new Dictionary<string, object?> { ["result"] = "ok" };

        _workflowService.GetWorkflowAsync(_ownerUserId, workflowId, Arg.Any<CancellationToken>())
            .Returns(MakeWorkflowResponse(workflowId));
        _workflowEngine
            .ExecuteAsync(
                Arg.Is(workflowId),
                Arg.Is<ReeveWorkflow.Abstractions.WorkflowFire?>(f => f == null),
                Arg.Is<IReadOnlyDictionary<string, object?>?>(i => ReferenceEquals(i, inputs)),
                Arg.Is<Guid?>(p => p == _executionId),
                Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(engineOutput);

        var result = await _sut.TriggerWorkflowAsync(workflowId, inputs);

        result.Should().BeSameAs(engineOutput);
        await _workflowEngine.Received(1).ExecuteAsync(
            Arg.Is(workflowId),
            Arg.Is<ReeveWorkflow.Abstractions.WorkflowFire?>(f => f == null),
            Arg.Is<IReadOnlyDictionary<string, object?>?>(i => ReferenceEquals(i, inputs)),
            Arg.Is<Guid?>(p => p == _executionId),
            Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TriggerWorkflowAsync_WhoseStartIsRefused_ThrowsARefusalTheScriptCanName(bool doesNotCompile)
    {
        var workflowId = Guid.NewGuid();
        var calledId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        _workflowService.GetWorkflowAsync(_ownerUserId, workflowId, Arg.Any<CancellationToken>())
            .Returns(MakeWorkflowResponse(workflowId));
        Exception refusal = doesNotCompile
            ? new ReeveWorkflow.Core.Compilation.WorkflowDoesNotCompileException(
                [new ReeveWorkflow.Core.Compilation.CompilationDiagnostic("block-type-unknown", "no block 'x'", "n1",
                    PortName: "in", CanvasPath: [new ReeveWorkflow.Core.Compilation.CanvasPathSegment("loop", "body")])],
                calledId, versionId)
            : new ReeveWorkflow.Core.Compilation.WorkflowCompilationUnansweredException(
                calledId, versionId, new TimeoutException("the verdict store did not answer"));
        _workflowEngine
            .ExecuteAsync(Arg.Is(workflowId), Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
                Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<string, object?>>>(_ =>
                Task.FromException<IReadOnlyDictionary<string, object?>>(refusal));

        var act = async () => await _sut.TriggerWorkflowAsync(workflowId);

        var thrown = (await act.Should().ThrowExactlyAsync<WorkflowVersionRefusedException>(
            "a script catches what it can name, and it can name nothing of the engine's")).Which;
        thrown.WorkflowId.Should().Be(workflowId);
        thrown.RefusedWorkflowId.Should().Be(calledId);
        thrown.RefusedVersionId.Should().Be(versionId);
        thrown.Message.Should().Be(refusal.Message);
        if (doesNotCompile)
        {
            thrown.Reason.Should().Be(WorkflowStartRefusalReason.DoesNotCompile);
            thrown.Problems.Should().ContainSingle().Which.Should().BeEquivalentTo(new Reeve.Contracts.CompilationDiagnosticResponse(
                "block-type-unknown", "no block 'x'", "n1", "in", [new Reeve.Contracts.CanvasPathSegmentResponse("loop", "body")], null),
                "a script places a problem inside a sub-canvas by its path and port");
        }
        else
        {
            thrown.Reason.Should().Be(WorkflowStartRefusalReason.CompilationUnanswered);
            thrown.Problems.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task TriggerWorkflowAsync_WhoseRunAdmissionDidNotStart_ThrowsNotAdmitted_InsteadOfReturningOutputs()
    {
        var workflowId = Guid.NewGuid();
        _workflowService.GetWorkflowAsync(_ownerUserId, workflowId, Arg.Any<CancellationToken>())
            .Returns(MakeWorkflowResponse(workflowId));
        _workflowEngine
            .ExecuteAsync(Arg.Is(workflowId), Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
                Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                WorkflowSubRunOutcomeScope.Take()?.ReportRefused("skipped (single_mode_busy)");
                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>();
            });

        var act = async () => await _sut.TriggerWorkflowAsync(workflowId);

        var thrown = (await act.Should().ThrowExactlyAsync<Reeve.PluginAbstractions.WorkflowStartRefusedException>(
            "a run admission did not start produced no outputs for the script to read")).Which;
        thrown.WorkflowId.Should().Be(workflowId);
        thrown.Reason.Should().Be(WorkflowStartRefusalReason.NotAdmitted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TriggerWorkflowAsync_WhoseRunParks_ThrowsParkedNamingTheRun_AndOneThatEndsReturnsItsOutputs(bool parks)
    {
        var workflowId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var partial = new Dictionary<string, object?> { ["result"] = "so far" };
        _workflowService.GetWorkflowAsync(_ownerUserId, workflowId, Arg.Any<CancellationToken>())
            .Returns(MakeWorkflowResponse(workflowId));
        _workflowEngine
            .ExecuteAsync(Arg.Is(workflowId), Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(),
                Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                WorkflowSubRunOutcomeScope.Take()?.Report(parked: parks, runId);
                return (IReadOnlyDictionary<string, object?>)partial;
            });

        var act = async () => await _sut.TriggerWorkflowAsync(workflowId);

        if (parks)
        {
            var thrown = (await act.Should().ThrowExactlyAsync<WorkflowParkedException>(
                "a parked run has not produced its outputs yet")).Which;
            thrown.WorkflowId.Should().Be(workflowId);
            thrown.ExecutionId.Should().Be(runId);
        }
        else
        {
            (await act.Should().NotThrowAsync()).Which.Should().BeSameAs(partial);
        }
    }

    [Fact]
    public async Task TriggerWorkflowAsync_WithAStarter_GivesItTheChainOldestFirst_AndNeverAsksTheEngine()
    {
        var outer = Guid.NewGuid();
        var inner = Guid.NewGuid();
        var starter = Substitute.For<IScriptWorkflowStarter>();
        var starts = new List<ScriptWorkflowStart>();
        ScriptHostServices? sut = null;
        starter.StartAsync(Arg.Any<ScriptWorkflowStart>(), Arg.Any<ILogger>(), Arg.Any<CancellationToken>())
            .Returns<Task<Infrastructure.Automations.WorkflowStartAnswer>>(async call =>
            {
                var start = call.Arg<ScriptWorkflowStart>();
                starts.Add(start);
                if (start.WorkflowId == outer)
                    await sut!.TriggerWorkflowAsync(inner);
                return new Infrastructure.Automations.WorkflowStartAnswer.Returned(new Dictionary<string, object?>());
            });
        Owns(outer);
        Owns(inner);
        await using var provider = WithStarter(starter);
        sut = new ScriptHostServices(
            _ownerUserId, _executionId, _logger, provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IHttpClientFactory>(), cancellationToken: CancellationToken.None);

        await sut.TriggerWorkflowAsync(outer);

        starts.Should().HaveCount(2);
        starts[0].StartChain.Should().Equal(outer);
        starts[1].StartChain.Should().Equal(outer, inner);
        starts[0].ParentExecutionId.Should().Be(_executionId);
        _workflowEngine.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task TriggerWorkflowAsync_WithAStarterWhoseRunParks_ThrowsParkedNamingTheRun()
    {
        var workflowId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var starter = Substitute.For<IScriptWorkflowStarter>();
        starter.StartAsync(Arg.Any<ScriptWorkflowStart>(), Arg.Any<ILogger>(), Arg.Any<CancellationToken>())
            .Returns(new Infrastructure.Automations.WorkflowStartAnswer.Parked(runId));
        Owns(workflowId);
        await using var provider = WithStarter(starter);
        var sut = new ScriptHostServices(
            _ownerUserId, _executionId, _logger, provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IHttpClientFactory>(), cancellationToken: CancellationToken.None);

        var act = async () => await sut.TriggerWorkflowAsync(workflowId);

        (await act.Should().ThrowExactlyAsync<WorkflowParkedException>()).Which.ExecutionId.Should().Be(runId);
    }

    private void Owns(Guid workflowId) =>
        _workflowService.GetWorkflowAsync(_ownerUserId, workflowId, Arg.Any<CancellationToken>())
            .Returns(MakeWorkflowResponse(workflowId));

    private ServiceProvider WithStarter(IScriptWorkflowStarter starter)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _workflowService);
        services.AddScoped(_ => _workflowEngine);
        services.AddSingleton(starter);
        services.AddHttpClient(string.Empty);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task TriggerWorkflowAsync_WhenNotOwned_Throws_AndNeverExecutes()
    {
        var workflowId = Guid.NewGuid();
        _workflowService.GetWorkflowAsync(_ownerUserId, workflowId, Arg.Any<CancellationToken>())
            .Returns<WorkflowResponse>(_ => throw new WorkflowNotFoundException(workflowId));

        var act = async () => await _sut.TriggerWorkflowAsync(workflowId);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await _workflowEngine.DidNotReceiveWithAnyArgs().ExecuteAsync(
            default, default, default, default, default, default, default);
    }

    [Fact]
    public async Task TriggerWorkflowAsync_WhenDepthCapExceeded_Throws()
    {
        const int maxDepth = 10;
        var ids = Enumerable.Range(0, maxDepth + 1).Select(_ => Guid.NewGuid()).ToArray();
        var nextIdQueue = new Queue<Guid>(ids.Skip(1));
        var exceptions = new List<Exception?>();

        _workflowService.GetWorkflowAsync(Arg.Is(_ownerUserId), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(MakeWorkflowResponse(ids[0]));

        _workflowEngine
            .ExecuteAsync(Arg.Any<Guid>(), Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (nextIdQueue.TryDequeue(out var nextId))
                    exceptions.Add(await Record.ExceptionAsync(() => _sut.TriggerWorkflowAsync(nextId)));
                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>();
            });

        await _sut.TriggerWorkflowAsync(ids[0]);

        exceptions.Should().HaveCount(maxDepth, "engine re-enters exactly {0} times before the cap", maxDepth);
        exceptions[0].Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("depth",
                "the innermost engine re-entry must capture the depth-cap InvalidOperationException");
        exceptions.Skip(1).Should().NotBeEmpty().And.AllSatisfy(e => e.Should().BeNull(),
            "all outer engine re-entries must succeed (the depth guard only fires at the deepest level)");
    }

    [Fact]
    public async Task TriggerWorkflowAsync_WhenWorkflowReEntersItself_DetectsCycle()
    {
        var workflowId = Guid.NewGuid();
        Exception? reentryException = null;

        _workflowService.GetWorkflowAsync(_ownerUserId, workflowId, Arg.Any<CancellationToken>())
            .Returns(MakeWorkflowResponse(workflowId));

        _workflowEngine
            .ExecuteAsync(workflowId, Arg.Any<ReeveWorkflow.Abstractions.WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                reentryException = await Record.ExceptionAsync(() => _sut.TriggerWorkflowAsync(workflowId));
                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>();
            });

        await _sut.TriggerWorkflowAsync(workflowId);

        reentryException.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("cycle");
    }

    [Fact]
    public async Task GetHelperValueAsync_ProjectsToSlimValue_DroppingAdminFields()
    {
        var helperId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var dto = MakeHelperDto(helperId, deviceId);
        _helperService.GetAsync(helperId, Arg.Any<CancellationToken>()).Returns(dto);

        var result = await _sut.GetHelperValueAsync(helperId);

        result.Should().NotBeNull();
        result!.Id.Should().Be(helperId);
        result.Name.Should().Be(dto.Name);
        result.Type.Should().Be(dto.Type);
        result.ValueJson.Should().Be(dto.ValueJson);
        result.AttachedToLogicalDeviceId.Should().Be(deviceId);
    }

    [Fact]
    public async Task GetHelperValueAsync_WhenNotFound_ReturnsNull()
    {
        var helperId = Guid.NewGuid();
        _helperService.GetAsync(helperId, Arg.Any<CancellationToken>()).Returns((HelperDto?)null);

        var result = await _sut.GetHelperValueAsync(helperId);

        result.Should().BeNull();
    }

    [Fact]
    public async Task ListHelpersAsync_ForwardsFilter_AndProjectsEach()
    {
        var deviceId = Guid.NewGuid();
        var dto = MakeHelperDto(Guid.NewGuid(), deviceId);
        _helperService.ListAsync(deviceId, Arg.Any<CancellationToken>()).Returns(new[] { dto });

        var result = await _sut.ListHelpersAsync(deviceId);

        result.Should().HaveCount(1);
        result[0].Id.Should().Be(dto.Id);
        result[0].AttachedToLogicalDeviceId.Should().Be(deviceId);
        await _helperService.Received(1).ListAsync(deviceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetHelperValueAsync_CallsService_AndReturnsVoid()
    {
        var helperId = Guid.NewGuid();
        _helperService.SetValueAsync(helperId, "true", Arg.Any<CancellationToken>())
            .Returns(MakeHelperDto(helperId, null));

        await _sut.SetHelperValueAsync(helperId, "true");

        await _helperService.Received(1).SetValueAsync(helperId, "true", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IncrementHelperAsync_CallsService_AndReturnsVoid()
    {
        var helperId = Guid.NewGuid();
        _helperService.IncrementAsync(helperId, 5, Arg.Any<CancellationToken>())
            .Returns(MakeHelperDto(helperId, null));

        await _sut.IncrementHelperAsync(helperId, 5);

        await _helperService.Received(1).IncrementAsync(helperId, 5, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendNotificationAsync_WhenUserIdOmitted_DefaultsToOwner()
    {
        await _sut.SendNotificationAsync("Title", "Message", "info");

        await _notificationService.Received(1)
            .SendNotificationAsync(_ownerUserId, "Title", "Message", "info", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendNotificationAsync_WhenUserIdProvided_HonorsRecipient()
    {
        var recipient = Guid.NewGuid();

        await _sut.SendNotificationAsync("Title", "Message", userId: recipient);

        await _notificationService.Received(1)
            .SendNotificationAsync(recipient, "Title", "Message", null, null, Arg.Any<CancellationToken>());
        await _notificationService.DidNotReceive()
            .SendNotificationAsync(_ownerUserId, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CameraNotificationMedia?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListRoomsAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var expected = Array.Empty<RoomResponse>();
        _householdService.GetRoomsAsync(_ownerUserId, Arg.Any<CancellationToken>()).Returns(expected);

        var result = await _sut.ListRoomsAsync();

        result.Should().BeEquivalentTo(expected.ToRecords());
        await _householdService.Received(1).GetRoomsAsync(_ownerUserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetHomeInfoAsync_PassesOwnerUserId_AndReturnsServiceResult()
    {
        var expected = new HomeResponse(Guid.NewGuid(), "Home", 1.0, 2.0, 100.0, "UTC", DateTimeOffset.UtcNow);
        _householdService.GetHomeAsync(_ownerUserId, Arg.Any<CancellationToken>()).Returns(expected);

        var result = await _sut.GetHomeInfoAsync();

        result.Should().BeEquivalentTo(PluginFacadeRecordMapper.ToRecord(expected));
        await _householdService.Received(1).GetHomeAsync(_ownerUserId, Arg.Any<CancellationToken>());
    }

    private static SceneResponse MakeSceneResponse(Guid sceneId) => new(
        Id: sceneId,
        Name: "Test Scene",
        Description: null,
        Icon: null,
        Color: null,
        IsEnabled: true,
        BypassExecutorPermissions: true,
        LastActivatedAtUtc: null,
        CreatedAtUtc: DateTimeOffset.UtcNow,
        UpdatedAtUtc: DateTimeOffset.UtcNow,
        Actions: Array.Empty<SceneDeviceActionResponse>());

    private static WorkflowResponse MakeWorkflowResponse(Guid workflowId) => new(
        Id: workflowId,
        Name: "Test Workflow",
        Description: null,
        HostMetadata: null,
        DefinitionJson: "{}",
        InputParametersJson: null,
        OutputParametersJson: null,
        HasImportWarnings: false,
        ImportWarningsJson: null,
        ExecutionTimeoutSeconds: null,
        RetryPolicyJson: null,
        CreatedByUserId: Guid.NewGuid(),
        CreatedAtUtc: DateTimeOffset.UtcNow,
        UpdatedAtUtc: DateTimeOffset.UtcNow,
        CurrentVersionId: null,
        DraftVersionId: null);

    private static HelperDto MakeHelperDto(Guid helperId, Guid? attachedDeviceId) => new(
        Id: helperId,
        Type: HelperTypes.Counter,
        Name: "test_counter",
        DisplayName: "Test Counter",
        ValueJson: "7",
        ConfigJson: "{\"secret\":\"admin-only\"}",
        AttachedToLogicalDeviceId: attachedDeviceId,
        CreatedAtUtc: DateTimeOffset.UtcNow,
        UpdatedAtUtc: DateTimeOffset.UtcNow,
        ExpressionBody: "admin-only-expression",
        EvaluationDebounceMs: 250,
        Dependencies: new[] { "admin-only-dep" });

    private static TypedDeviceDetailResponse MakeDetailResponse(Guid deviceId) => new(
        Id: deviceId,
        SourceId: "src",
        FriendlyName: "Test Device",
        DeviceType: "Light",
        Availability: "Online",
        RoomId: null,
        RoomName: null,
        CategoryId: null,
        CategoryKey: null,
        CategoryName: null,
        CapturedAtUtc: null,
        LastSeenAtUtc: null,
        Freshness: "Fresh",
        State: null,
        IsControllable: true,
        Capabilities: Array.Empty<DeviceCapabilityResponse>(),
        EffectiveAccess: new EffectiveDeviceAccessResponse(deviceId, CanView: true, CanControl: true, ResolutionSource: "test", OverrideMode: null),
        UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
        RecentCommands: Array.Empty<DeviceCommandLogResponse>());

    private static DeviceCommandResponse MakeCommandResponse(Guid deviceId) => new(
        CommandLogId: Guid.NewGuid(),
        DeviceId: deviceId,
        CommandName: "test",
        Status: "Completed",
        FailureReason: null,
        CreatedAtUtc: DateTimeOffset.UtcNow,
        CompletedAtUtc: DateTimeOffset.UtcNow);
}
