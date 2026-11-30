using System.Runtime.ExceptionServices;
using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class LaneAnswersTests
{
    private static PluginInstanceManager.LaneOutcome O(
        PluginInstanceManager.LaneRequestKind kind, CallResult result, Exception? failure = null,
        bool abandoned = false, bool callerCancelled = false,
        bool stopping = false, bool startHalfBegan = false) =>
        new(kind, result, failure is null ? null : ExceptionDispatchInfo.Capture(failure),
            abandoned, callerCancelled, stopping, startHalfBegan);

    private static void Check(PluginInstanceManager.LaneOutcome outcome, PluginInstanceManager.LaneRole role,
        Type resultType, PluginInstanceManager.AnswerThrow answerThrow, Exception? failure = null)
    {
        var answer = PluginInstanceManager.LaneAnswers.Answer(outcome, role);
        answer.Result.Should().BeOfType(resultType);
        answer.Throw.Should().Be(answerThrow);
        if (failure is not null) answer.Failure!.SourceException.Should().BeSameAs(failure);
        else answer.Failure.Should().BeNull();
    }

    [Fact] public void Owner_own_cancel_abandoned_throws_cancellation() => Check(O(PluginInstanceManager.LaneRequestKind.Start, new CallResult.Cancelled(), abandoned: true, callerCancelled: true, startHalfBegan: true), PluginInstanceManager.LaneRole.OwnerThrowing, typeof(CallResult.Cancelled), PluginInstanceManager.AnswerThrow.Cancellation);
    [Fact] public void Owner_own_cancel_wins_over_supersession() => Check(O(PluginInstanceManager.LaneRequestKind.Restart, new CallResult.Cancelled(), abandoned: true, callerCancelled: true), PluginInstanceManager.LaneRole.OwnerThrowing, typeof(CallResult.Cancelled), PluginInstanceManager.AnswerThrow.Cancellation);
    [Fact] public void Owner_own_cancel_wins_over_host_stopping() => Check(O(PluginInstanceManager.LaneRequestKind.Reload, new CallResult.Refused(RefusalKind.Stopping), abandoned: true, callerCancelled: true, stopping: true), PluginInstanceManager.LaneRole.OwnerThrowing, typeof(CallResult.Refused), PluginInstanceManager.AnswerThrow.Cancellation);
    [Fact] public void Superseded_owner_returns_cancelled() => Check(O(PluginInstanceManager.LaneRequestKind.Restart, new CallResult.Cancelled(), abandoned: true), PluginInstanceManager.LaneRole.OwnerThrowing, typeof(CallResult.Cancelled), PluginInstanceManager.AnswerThrow.None);
    [Fact] public void Host_stopped_owner_returns_refused() => Check(O(PluginInstanceManager.LaneRequestKind.Reload, new CallResult.Refused(RefusalKind.Stopping), abandoned: true, stopping: true), PluginInstanceManager.LaneRole.OwnerThrowing, typeof(CallResult.Refused), PluginInstanceManager.AnswerThrow.None);
    [Theory][InlineData(true)][InlineData(false)] public void Stop_caller_cancel_never_throws(bool abandoned) => Check(O(PluginInstanceManager.LaneRequestKind.Stop, new CallResult.Cancelled(), abandoned: abandoned, callerCancelled: true), PluginInstanceManager.LaneRole.OwnerThrowing, typeof(CallResult.Cancelled), PluginInstanceManager.AnswerThrow.None);
    [Fact] public void Forget_never_throws() => Check(O(PluginInstanceManager.LaneRequestKind.Forget, new CallResult.Cancelled(), abandoned: true, callerCancelled: true), PluginInstanceManager.LaneRole.OwnerThrowing, typeof(CallResult.Cancelled), PluginInstanceManager.AnswerThrow.None);
    [Fact] public void Owner_throws_failed_operation_exception() { var ex = new InvalidOperationException(); Check(O(PluginInstanceManager.LaneRequestKind.Start, new CallResult.Failed("failed", null), ex, startHalfBegan: true), PluginInstanceManager.LaneRole.OwnerThrowing, typeof(CallResult.Failed), PluginInstanceManager.AnswerThrow.Failure, ex); }
    [Fact] public void Judged_failure_returns_normally() => Check(O(PluginInstanceManager.LaneRequestKind.Start, new CallResult.Failed("failed", null), startHalfBegan: true), PluginInstanceManager.LaneRole.OwnerThrowing, typeof(CallResult.Failed), PluginInstanceManager.AnswerThrow.None);
    [Fact] public void Cancel_after_publish_answers_ok() => Check(O(PluginInstanceManager.LaneRequestKind.Start, new CallResult.Ok("1"), callerCancelled: true, startHalfBegan: true), PluginInstanceManager.LaneRole.OwnerThrowing, typeof(CallResult.Ok), PluginInstanceManager.AnswerThrow.None);
    [Fact] public void Reload_gone_throws_not_running() { var ex = new PluginInstanceNotRunningException(Guid.NewGuid()); Check(O(PluginInstanceManager.LaneRequestKind.Reload, new CallResult.Gone(), ex), PluginInstanceManager.LaneRole.OwnerThrowing, typeof(CallResult.Gone), PluginInstanceManager.AnswerThrow.Failure, ex); }
    [Theory]
    [InlineData(true, 0)][InlineData(false, 0)][InlineData(true, 1)][InlineData(false, 1)][InlineData(true, 2)][InlineData(false, 2)]
    public void Result_roles_never_throw(bool owner, int scenario)
    {
        var role = owner ? PluginInstanceManager.LaneRole.OwnerResult : PluginInstanceManager.LaneRole.JoinerResult;
        var (outcome, resultType) = scenario switch
        {
            0 => (O(PluginInstanceManager.LaneRequestKind.Start, new CallResult.Cancelled(), abandoned: true, callerCancelled: true, startHalfBegan: true), typeof(CallResult.Cancelled)),
            1 => (O(PluginInstanceManager.LaneRequestKind.Reload, new CallResult.Refused(RefusalKind.Stopping), abandoned: true, callerCancelled: true, stopping: true), typeof(CallResult.Refused)),
            _ => (O(PluginInstanceManager.LaneRequestKind.Start, new CallResult.Failed("failed", null), new InvalidOperationException(), startHalfBegan: true), typeof(CallResult.Failed)),
        };
        Check(outcome, role, resultType, PluginInstanceManager.AnswerThrow.None);
    }
    [Fact] public void Joiner_throws_failure_of_joined_start() { var ex = new InvalidOperationException(); Check(O(PluginInstanceManager.LaneRequestKind.Start, new CallResult.Failed("failed", null), ex, startHalfBegan: true), PluginInstanceManager.LaneRole.JoinerThrowing, typeof(CallResult.Failed), PluginInstanceManager.AnswerThrow.Failure, ex); }
    [Fact] public void Joiner_does_not_throw_owner_cancel() => Check(O(PluginInstanceManager.LaneRequestKind.Start, new CallResult.Cancelled(), abandoned: true, callerCancelled: true, startHalfBegan: true), PluginInstanceManager.LaneRole.JoinerThrowing, typeof(CallResult.Cancelled), PluginInstanceManager.AnswerThrow.None);
    [Theory][InlineData(true)][InlineData(false)] public void Joiner_before_restart_start_half_is_cancelled(bool throwing) { var role = throwing ? PluginInstanceManager.LaneRole.JoinerThrowing : PluginInstanceManager.LaneRole.JoinerResult; Check(O(PluginInstanceManager.LaneRequestKind.Restart, new CallResult.FailedToStop("stop", null), new InvalidOperationException()), role, typeof(CallResult.Cancelled), PluginInstanceManager.AnswerThrow.None); }
    [Fact] public void Joiner_before_start_half_while_stopping_is_refused() => Check(O(PluginInstanceManager.LaneRequestKind.Restart, new CallResult.Refused(RefusalKind.Stopping), new InvalidOperationException(), stopping: true), PluginInstanceManager.LaneRole.JoinerResult, typeof(CallResult.Refused), PluginInstanceManager.AnswerThrow.None);
    [Fact] public void Joiner_gets_restart_start_half_result() => Check(O(PluginInstanceManager.LaneRequestKind.Restart, new CallResult.NotStarted(NotStartedReason.RowGone), startHalfBegan: true), PluginInstanceManager.LaneRole.JoinerResult, typeof(CallResult.NotStarted), PluginInstanceManager.AnswerThrow.None);
    [Fact] public void Observer_receives_failure_without_throwing() { var ex = new InvalidOperationException(); Check(O(PluginInstanceManager.LaneRequestKind.Start, new CallResult.Failed("failed", null), ex, startHalfBegan: true), PluginInstanceManager.LaneRole.Observer, typeof(CallResult.Failed), PluginInstanceManager.AnswerThrow.None, ex); }
    [Fact] public void Observer_of_abandoned_operation_gets_no_exception() => Check(O(PluginInstanceManager.LaneRequestKind.Restart, new CallResult.Cancelled(), abandoned: true), PluginInstanceManager.LaneRole.Observer, typeof(CallResult.Cancelled), PluginInstanceManager.AnswerThrow.None);
    [Theory][InlineData(0)][InlineData(1)][InlineData(2)][InlineData(3)] public void Pre_cancelled_throwing_call_throws(int kindValue) { var answer = PluginInstanceManager.LaneAnswers.ForOwnCancel((PluginInstanceManager.LaneRequestKind)kindValue, PluginInstanceManager.LaneRole.OwnerThrowing, false); answer.Result.Should().BeOfType<CallResult.Cancelled>(); answer.Throw.Should().Be(PluginInstanceManager.AnswerThrow.Cancellation); }
    [Fact] public void Pre_cancelled_result_call_while_stopping_is_refused() { var answer = PluginInstanceManager.LaneAnswers.ForOwnCancel(PluginInstanceManager.LaneRequestKind.Start, PluginInstanceManager.LaneRole.OwnerResult, true); answer.Result.Should().BeOfType<CallResult.Refused>(); answer.Throw.Should().Be(PluginInstanceManager.AnswerThrow.None); }
    [Fact] public void Pre_cancelled_forget_returns() { var answer = PluginInstanceManager.LaneAnswers.ForOwnCancel(PluginInstanceManager.LaneRequestKind.Forget, PluginInstanceManager.LaneRole.OwnerThrowing, false); answer.Result.Should().BeOfType<CallResult.Cancelled>(); answer.Throw.Should().Be(PluginInstanceManager.AnswerThrow.None); }
    [Fact] public void Joiners_own_cancel_throws_own_cancellation() { var answer = PluginInstanceManager.LaneAnswers.ForOwnCancel(PluginInstanceManager.LaneRequestKind.Start, PluginInstanceManager.LaneRole.JoinerThrowing, false); answer.Throw.Should().Be(PluginInstanceManager.AnswerThrow.Cancellation); }
}
