using Reeve.Domain.Alerts;

namespace Reeve.Application.ReplicaStatus;

public static class PoolClientFaultText
{
    public static readonly TimeSpan AlertAfter = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan BuildMismatchAfter = TimeSpan.FromMinutes(10);

    private const string GatewayUnreachable = "The gateway {gateway} of pool '{pool}' cannot be reached from replica {replica}.";
    private const string NoGateway = "Replica {replica} finds no active gateway of pool '{pool}'.";
    private const string BuildMismatch = "Pool '{pool}' runs build {actual} beside this replica's build {expected} for more than {minutes} minutes (replica {replica}).";
    private const string ClientNotCreated = "Replica {replica} could not create the client of pool '{pool}': {reason}.";
    private const string CertificateRefused = "Replica {replica} refuses the certificate of a silo of pool '{pool}': {reason}.";
    private const string Unknown = "Replica {replica} reports a fault of pool '{pool}' that this build does not know (kind {kind}){detail}.";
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
            ["minutes"] = BuildMismatchAfter.TotalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        return fault.Kind switch
        {
            PoolClientFaultKind.GatewayUnreachable => fault.Gateways.Select(gateway => AlertMessages.Fill(GatewayUnreachable, new Dictionary<string, string>(values) { ["gateway"] = gateway })),
            PoolClientFaultKind.NoGateway => [AlertMessages.Fill(NoGateway, values)],
            PoolClientFaultKind.BuildMismatch => [AlertMessages.Fill(BuildMismatch, values)],
            PoolClientFaultKind.MembershipUnreadable => [AlertMessages.Fill(MembershipUnreadable, values)],
            PoolClientFaultKind.ClientNotCreated => [AlertMessages.Fill(ClientNotCreated, values)],
            PoolClientFaultKind.CertificateRefused => [AlertMessages.Fill(CertificateRefused, values)],
            _ => [AlertMessages.Fill(Unknown, new Dictionary<string, string>(values) { ["kind"] = ((int)fault.Kind).ToString(System.Globalization.CultureInfo.InvariantCulture), ["detail"] = fault.Reason is null ? string.Empty : $": {values["reason"]}" })],
        };
    }
}
