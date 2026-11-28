using Reeve.Adapters.Protocol.Session;

namespace Reeve.Adapters.Protocol.MockGateway;

/// <summary>Why a HELLO frame failed the mock gateway's shape check. A closed set so tests can assert the exact reason.</summary>
public enum HelloConformanceError
{
    None = 0,
    MissingInstanceId,
    InstanceIdNotAGuid,
    InstanceIdMismatch,
    MissingAppVersion,
    MissingSpecHash,
    MissingProtocol,
    MissingProtocolVersion,
    MissingProtocolMinSupported
}

/// <summary>Outcome of the HELLO shape check.</summary>
public readonly record struct HelloConformanceResult(bool IsValid, HelloConformanceError Error)
{
    public static readonly HelloConformanceResult Valid = new(true, HelloConformanceError.None);
    public static HelloConformanceResult Invalid(HelloConformanceError error) => new(false, error);
}

/// <summary>Pure verification that a HELLO frame carries the fields the real gateway requires. Kept apart
/// from the socket handling so both mock gateway variants share one definition of "correct HELLO".</summary>
public static class HelloConformance
{
    /// <summary>Verifies the required HELLO fields. With <paramref name="expectedInstanceId"/> the HELLO's
    /// instance id must parse to that GUID — the route-to-HELLO binding. <c>apiSchema</c> stays optional.</summary>
    public static HelloConformanceResult Verify(HelloFrame? hello, Guid? expectedInstanceId = null)
    {
        if (hello is null)
        {
            return HelloConformanceResult.Invalid(HelloConformanceError.MissingInstanceId);
        }

        if (string.IsNullOrWhiteSpace(hello.InstanceId))
        {
            return HelloConformanceResult.Invalid(HelloConformanceError.MissingInstanceId);
        }

        if (!Guid.TryParse(hello.InstanceId, out var helloInstance) || helloInstance == Guid.Empty)
        {
            return HelloConformanceResult.Invalid(HelloConformanceError.InstanceIdNotAGuid);
        }

        if (expectedInstanceId is { } expected && helloInstance != expected)
        {
            return HelloConformanceResult.Invalid(HelloConformanceError.InstanceIdMismatch);
        }

        if (string.IsNullOrWhiteSpace(hello.AppVersion))
        {
            return HelloConformanceResult.Invalid(HelloConformanceError.MissingAppVersion);
        }

        if (string.IsNullOrWhiteSpace(hello.SpecHash))
        {
            return HelloConformanceResult.Invalid(HelloConformanceError.MissingSpecHash);
        }

        if (hello.Protocol is null)
        {
            return HelloConformanceResult.Invalid(HelloConformanceError.MissingProtocol);
        }

        if (string.IsNullOrWhiteSpace(hello.Protocol.Version))
        {
            return HelloConformanceResult.Invalid(HelloConformanceError.MissingProtocolVersion);
        }

        if (string.IsNullOrWhiteSpace(hello.Protocol.MinSupported))
        {
            return HelloConformanceResult.Invalid(HelloConformanceError.MissingProtocolMinSupported);
        }

        return HelloConformanceResult.Valid;
    }
}
