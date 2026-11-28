namespace Reeve.Infrastructure.Workloads.Consent;

public enum WorkloadRunVerdict
{
    Run = 0,

    HoldDisabled = 1,

    HoldConsent = 2,
}

public static class WorkloadRunDecision
{
    public static WorkloadRunVerdict Decide(bool instanceEnabled, bool consentHoldsAnyWorkload)
        => !instanceEnabled
            ? WorkloadRunVerdict.HoldDisabled
            : consentHoldsAnyWorkload ? WorkloadRunVerdict.HoldConsent : WorkloadRunVerdict.Run;
}
