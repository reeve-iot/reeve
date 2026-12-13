namespace Reeve.Egress;

public sealed record EgressDestinationPolicy(Func<Uri, bool> IsAllowed, string PolicyName);
