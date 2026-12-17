using Reeve.Domain.Alerts;

namespace Reeve.Application.ReplicaStatus;

public static class PoolClientFaultText
{
    public static readonly TimeSpan AlertAfter = TimeSpan.FromMinutes(2);

    private const string GatewayUnreachable = "The gateway {gateway} of pool '{pool}' cannot be reached from replica {replica}.";
    private const string NoGateway = "Replica {replica} finds no active gateway of pool '{pool}'.";
    private const string BuildMismatch = "Replica {replica} refuses pool '{pool}': build_mismatch. The pool is build {actual}, this backend is build {expected}.";
    private const string ClientNotCreated = "Replica {replica} could not create the client of pool '{pool}': {reason}.";
    private const string MembershipUnreadable = "Replica {replica} cannot read the membership of pool '{pool}': {reason}.";

    public static IEnumerable<string> Sentences(string replica, PoolClientFaultStatus fault)
    {
        var values = new Dictionary<string, string>
        {
            ["replica"] = replica,
            ["pool"] = fault.PoolId,
            ["reason"] = fault.Reason?.Trim().TrimEnd('.', ' ') ?? "no reason recorded",
            ["expected"] = fault.ExpectedBuild ?? "unknown",
            ["actual"] = fault.ActualBuild ?? "unknown",
        };
        return fault.Kind switch
        {
            PoolClientFaultKind.GatewayUnreachable => fault.Gateways.Select(gateway => AlertMessages.Fill(GatewayUnreachable, new Dictionary<string, string>(values) { ["gateway"] = gateway })),
            PoolClientFaultKind.NoGateway => [AlertMessages.Fill(NoGateway, values)],
            PoolClientFaultKind.BuildMismatch => [AlertMessages.Fill(BuildMismatch, values)],
            PoolClientFaultKind.MembershipUnreadable => [AlertMessages.Fill(MembershipUnreadable, values)],
            PoolClientFaultKind.ClientNotCreated => [AlertMessages.Fill(ClientNotCreated, values)],
            _ => throw new InvalidOperationException($"The pool client fault kind {fault.Kind} is not a known case."),
        };
    }
}
