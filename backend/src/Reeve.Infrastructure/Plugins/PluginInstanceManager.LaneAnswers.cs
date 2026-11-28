using System.Runtime.ExceptionServices;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginInstanceManager
{
    internal enum LaneRole { OwnerThrowing, OwnerResult, JoinerThrowing, JoinerResult, Observer }
    internal enum AnswerThrow { None, Cancellation, Failure }

    internal readonly record struct LaneOutcome(
        LaneRequestKind Kind, CallResult Result, ExceptionDispatchInfo? Failure,
        bool Abandoned, bool CallerCancelled, bool Stopping, bool StartHalfBegan);

    internal readonly record struct LaneAnswer(CallResult Result, AnswerThrow Throw, ExceptionDispatchInfo? Failure);

    internal static class LaneAnswers
    {
        internal static LaneAnswer Answer(LaneOutcome o, LaneRole role) => role switch
        {
            LaneRole.JoinerThrowing or LaneRole.JoinerResult when o.Abandoned || !o.StartHalfBegan
                => new(Cancelled(o.Stopping), AnswerThrow.None, null),
            LaneRole.OwnerThrowing when o.Abandoned
                => new(o.Result,
                    o.CallerCancelled && o.Kind is not (LaneRequestKind.Stop or LaneRequestKind.Forget)
                        ? AnswerThrow.Cancellation : AnswerThrow.None,
                    null),
            LaneRole.OwnerThrowing or LaneRole.JoinerThrowing
                => new(o.Result, o.Failure is null ? AnswerThrow.None : AnswerThrow.Failure, o.Failure),
            LaneRole.Observer => new(o.Result, AnswerThrow.None, o.Abandoned ? null : o.Failure),
            _ => new(o.Result, AnswerThrow.None, null),
        };

        internal static LaneAnswer ForOwnCancel(LaneRequestKind kind, LaneRole role, bool stopping) =>
            new(Cancelled(stopping),
                (role is LaneRole.OwnerThrowing or LaneRole.JoinerThrowing) && kind is not LaneRequestKind.Forget
                    ? AnswerThrow.Cancellation : AnswerThrow.None,
                null);

        private static CallResult Cancelled(bool stopping) =>
            stopping ? new CallResult.Refused(RefusalKind.Stopping) : new CallResult.Cancelled();
    }
}
