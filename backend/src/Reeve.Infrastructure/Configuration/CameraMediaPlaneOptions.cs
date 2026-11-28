using System.Net.Http.Headers;
using System.Text;

namespace Reeve.Infrastructure.Configuration;

public sealed class CameraMediaPlaneOptions
{
    public const string SectionName = "Cameras:MediaPlane";

    public bool Enabled { get; init; }

    public List<string> ViewerStunUrls { get; init; } = [];

    public Uri? ControlAddress { get; init; }

    public Uri? SignallingAddress { get; init; }

    public string? Username { get; init; }

    public string? Password { get; init; }

    public Uri? IngestAddress { get; init; }

    public string? IngestSecret { get; init; }

    public TimeSpan PlaneReadTimeout { get; init; } = TimeSpan.FromSeconds(14);

    public TimeSpan PathReadyWait { get; init; } = TimeSpan.FromSeconds(4);

    public static readonly TimeSpan LadderStep = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan MaxPathReadyWait = LadderStep * 4;

    private readonly TimeSpan? ingestBudget;

    public TimeSpan IngestBudget
    {
        get => ingestBudget ?? PlaneReadTimeout - LadderStep;
        init => ingestBudget = value;
    }

    private readonly TimeSpan? whepWait;

    public TimeSpan WhepWait
    {
        get => whepWait ?? PlaneReadTimeout + LadderStep;
        init => whepWait = value;
    }

    public TimeSpan IngestCandidateGrace { get; init; } = TimeSpan.FromMilliseconds(750);

    public int IngestCapacity { get; init; } = 32;

    public bool ServesIngest =>
        IsConfigured && IngestAddress is not null && !string.IsNullOrEmpty(IngestSecret);

    public bool IsConfigured =>
        Enabled && ControlAddress is not null && SignallingAddress is not null && !string.IsNullOrEmpty(Username);

    public Uri? RemuxAddress { get; init; }

    public Uri? RtspAddress { get; init; }

    public string? EncoderHardware { get; init; }

    public bool IsRemuxConfigured =>
        IsConfigured
        && RemuxAddress is { IsAbsoluteUri: true }
        && RtspAddress is { IsAbsoluteUri: true, UserInfo: "" };

    public AuthenticationHeaderValue? AuthenticationHeader() =>
        string.IsNullOrEmpty(Username)
            ? null
            : new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}")));
}
