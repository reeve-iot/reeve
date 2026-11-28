using Reeve.Adapters.Protocol.Session;

namespace Reeve.Infrastructure.Workloads.Gateway;

public enum WorkloadHandshakeRejection
{
    None = 0,

    MalformedRoute,

    MissingCredential,

    InvalidCredential,

    MissingHello,

    InstanceBindingMismatch,

    MalformedHello,

    ProtocolIncompatible
}

public readonly record struct WorkloadHandshakeResult(WorkloadHandshakeRejection Rejection)
{
    public bool IsAccepted => Rejection == WorkloadHandshakeRejection.None;

    public static readonly WorkloadHandshakeResult Accepted = new(WorkloadHandshakeRejection.None);

    public static WorkloadHandshakeResult Reject(WorkloadHandshakeRejection rejection) => new(rejection);
}

public static class WorkloadHandshakeVerifier
{
    public static WorkloadHandshakeResult VerifyHello(Guid routeInstanceId, Guid tokenInstanceId, HelloFrame? hello)
    {
        if (hello is null || !HasRequiredFields(hello))
        {
            return WorkloadHandshakeResult.Reject(WorkloadHandshakeRejection.MalformedHello);
        }

        var binding = VerifyBinding(routeInstanceId, tokenInstanceId, hello);
        if (!binding.IsAccepted)
        {
            return binding;
        }

        if (!WorkloadProtocolPolicy.IsCompatibleWithBackend(hello.Protocol))
        {
            return WorkloadHandshakeResult.Reject(WorkloadHandshakeRejection.ProtocolIncompatible);
        }

        return WorkloadHandshakeResult.Accepted;
    }

    private static bool HasRequiredFields(HelloFrame hello) =>
        hello.Protocol is not null
        && !string.IsNullOrWhiteSpace(hello.Protocol.Version)
        && !string.IsNullOrWhiteSpace(hello.Protocol.MinSupported)
        && !string.IsNullOrWhiteSpace(hello.AppVersion)
        && !string.IsNullOrWhiteSpace(hello.SpecHash);

    public static WorkloadHandshakeResult VerifyBinding(Guid routeInstanceId, Guid tokenInstanceId, HelloFrame hello)
    {
        ArgumentNullException.ThrowIfNull(hello);

        if (!Guid.TryParse(hello.InstanceId, out var helloInstanceId) || helloInstanceId == Guid.Empty)
        {
            return WorkloadHandshakeResult.Reject(WorkloadHandshakeRejection.MissingHello);
        }

        if (routeInstanceId == Guid.Empty || tokenInstanceId == Guid.Empty)
        {
            return WorkloadHandshakeResult.Reject(WorkloadHandshakeRejection.InstanceBindingMismatch);
        }

        if (routeInstanceId != tokenInstanceId || routeInstanceId != helloInstanceId)
        {
            return WorkloadHandshakeResult.Reject(WorkloadHandshakeRejection.InstanceBindingMismatch);
        }

        return WorkloadHandshakeResult.Accepted;
    }
}
