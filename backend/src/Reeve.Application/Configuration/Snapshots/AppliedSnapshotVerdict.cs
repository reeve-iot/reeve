namespace Reeve.Application.Configuration.Snapshots;

public sealed record AppliedSnapshotVerdict
{
    private AppliedSnapshotVerdict(string? code, string? reason)
    {
        Code = code;
        Reason = reason;
    }

    public static AppliedSnapshotVerdict Applicable { get; } = new(null, null);

    public bool IsApplicable => Code is null;

    public string? Code { get; }

    public string? Reason { get; }

    public static AppliedSnapshotVerdict Pending(string code, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new AppliedSnapshotVerdict(code, reason);
    }
}
