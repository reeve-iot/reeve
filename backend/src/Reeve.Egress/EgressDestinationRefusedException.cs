namespace Reeve.Egress;

public sealed record EgressDestinationPolicy(Func<Uri, bool> IsAllowed, string PolicyName);

public sealed class EgressDestinationRefusedException : HttpRequestException
{
    public const string HostNotAllowedReason = "RepositoryHostNotAllowed";

    public const string RedirectNotAllowedReason = "RepositoryRedirectNotAllowed";

    public EgressDestinationRefusedException(Uri? redirectedFrom, Uri target, string policyName)
        : base(redirectedFrom is null
            ? $"The request to {target.Host} was not sent: the host is not on {policyName}."
            : $"{redirectedFrom.Host} redirected to {target.Host}, which is not on {policyName}; the redirect was not followed.")
    {
        RedirectedFrom = redirectedFrom;
        Target = target;
        Reason = redirectedFrom is null ? HostNotAllowedReason : RedirectNotAllowedReason;
    }

    public Uri? RedirectedFrom { get; }

    public Uri Target { get; }

    public string Reason { get; }
}
