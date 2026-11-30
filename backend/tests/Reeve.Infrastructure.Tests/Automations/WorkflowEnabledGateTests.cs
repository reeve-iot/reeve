using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowEnabledGateTests
{
    private readonly IWorkflowEnabledStates _states = Substitute.For<IWorkflowEnabledStates>();
    private readonly StartRefusals.RecordingLogger<WorkflowEnabledGate> _log = new();
    private readonly Guid _workflowId = Guid.NewGuid();
    private readonly WorkflowEnabledGate _sut;

    public WorkflowEnabledGateTests()
    {
        var scopes = new ServiceCollection().AddScoped(_ => _states).BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        _sut = new WorkflowEnabledGate(scopes, _log);
    }

    [Fact]
    public async Task A_workflow_stored_as_switched_off_may_not_start()
    {
        _states.FindAsync(_workflowId, Arg.Any<CancellationToken>()).Returns(false);

        (await _sut.IsEnabledAsync(_workflowId, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_workflow_stored_as_enabled_may_start()
    {
        _states.FindAsync(_workflowId, Arg.Any<CancellationToken>()).Returns(true);

        (await _sut.IsEnabledAsync(_workflowId, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_workflow_with_no_stored_state_may_start()
    {
        _states.FindAsync(_workflowId, Arg.Any<CancellationToken>()).Returns((bool?)null);

        (await _sut.IsEnabledAsync(_workflowId, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_state_that_cannot_be_read_lets_the_start_go_ahead_and_says_so()
    {
        _states.FindAsync(_workflowId, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException());

        (await _sut.IsEnabledAsync(_workflowId, CancellationToken.None)).Should().BeTrue();
        _log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain(_workflowId.ToString());
    }

    [Fact]
    public async Task A_cancelled_read_is_a_cancellation_and_not_an_answer()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _states.FindAsync(_workflowId, Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException());

        var act = () => _sut.IsEnabledAsync(_workflowId, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
