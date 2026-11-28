namespace Reeve.Mobile.Core.Services.Onboarding;

public interface IThreadCredentialsBoundary
{
    Task AddCredentialsAsync(string borderAgentId, string operationalDatasetTlv, CancellationToken ct = default);

    Task<ThreadCredentialsResult> GetAllActiveCredentialsAsync(CancellationToken ct = default);

    Task<ThreadCredentialsResult> GetPreferredCredentialsAsync(CancellationToken ct = default);

    Task<ThreadPreferredMatch> IsPreferredAsync(string operationalDatasetTlv, CancellationToken ct = default);

    bool IsConsentShowing { get; }

    void Note(string message);
}

public enum ThreadCredentialsStatus
{
    Ok,

    Declined,

    Failed,

    Busy,
}

public enum ThreadPreferredMatch
{
    Unknown,

    NotFound,

    NotMatched,

    Matched,
}

public sealed record ThreadCredentialsResult(ThreadCredentialsStatus Status, IReadOnlyList<ThreadNetworkInfo> Networks)
{
    public static ThreadCredentialsResult Declined { get; } = new(ThreadCredentialsStatus.Declined, []);

    public static ThreadCredentialsResult Failed { get; } = new(ThreadCredentialsStatus.Failed, []);

    public static ThreadCredentialsResult Busy { get; } = new(ThreadCredentialsStatus.Busy, []);

    public static ThreadCredentialsResult Ok(IReadOnlyList<ThreadNetworkInfo> networks) => new(ThreadCredentialsStatus.Ok, networks);
}

public sealed record ThreadNetworkInfo(string NetworkName, string ExtendedPanId, string OperationalDatasetTlv)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("NetworkName = ").Append(NetworkName).Append(", ExtendedPanId = ").Append(ExtendedPanId);
        return true;
    }
}
