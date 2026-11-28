using Reeve.Contracts;

namespace Reeve.Mobile.Core.Services.Ecosystems;

public enum EcosystemsCommissioningOutcome
{
    WindowOpen,

    WindowClosed,

    NoSnapshot,

    Failed,
}

public enum EcosystemsFailureReason
{
    BridgeNotConnected,

    NotPermitted,

    SessionExpired,

    Unreachable,

    OutcomeUnknown,

    OpenRefused,
}

public sealed record EcosystemsCommissioningResult
{
    private EcosystemsCommissioningResult(
        EcosystemsCommissioningOutcome outcome,
        MatterBridgeCommissioningStateResponse? state,
        EcosystemsFailureReason? reason)
    {
        Outcome = outcome;
        State = state;
        Reason = reason;
    }

    public EcosystemsCommissioningOutcome Outcome { get; }

    public MatterBridgeCommissioningStateResponse? State { get; }

    public EcosystemsFailureReason? Reason { get; }

    internal static EcosystemsCommissioningResult FromState(MatterBridgeCommissioningStateResponse state) =>
        new(
            state.WindowOpen ? EcosystemsCommissioningOutcome.WindowOpen : EcosystemsCommissioningOutcome.WindowClosed,
            state,
            null);

    internal static EcosystemsCommissioningResult NoSnapshot() =>
        new(EcosystemsCommissioningOutcome.NoSnapshot, null, null);

    internal static EcosystemsCommissioningResult Failure(EcosystemsFailureReason reason) =>
        new(EcosystemsCommissioningOutcome.Failed, null, reason);
}

public interface IEcosystemsApiClient
{
    Task<EcosystemsCommissioningResult> GetCommissioningStateAsync(CancellationToken cancellationToken = default);

    Task<EcosystemsCommissioningResult> OpenCommissioningWindowAsync(CancellationToken cancellationToken = default);
}
