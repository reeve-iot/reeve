using System.Net.Http.Headers;
using System.Text;

namespace Reeve.Infrastructure.Configuration;

public sealed class CameraMediaPlaneOptions
{
    public const string SectionName = "Cameras:MediaPlane";

    public bool Enabled { get; set; }

    public List<string> ViewerStunUrls { get; set; } = [];

    public Uri? ControlAddress { get; set; }

    public Uri? SignallingAddress { get; set; }

    public string? Username { get; set; }

    public string? Password { get; set; }

    public Uri? IngestAddress { get; set; }

    public string? IngestSecret { get; set; }

    public TimeSpan PlaneReadTimeout { get; set; } = TimeSpan.FromSeconds(14);

    public TimeSpan PathReadyWait { get; set; } = TimeSpan.FromSeconds(4);

    public static readonly TimeSpan LadderStep = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan MaxPathReadyWait = LadderStep * 4;

    private TimeSpan? ingestBudget;

    public TimeSpan IngestBudget
    {
        get => ingestBudget ?? PlaneReadTimeout - LadderStep;
        set => ingestBudget = value;
    }

    private TimeSpan? whepWait;

    public TimeSpan WhepWait
    {
        get => whepWait ?? PlaneReadTimeout + LadderStep;
        set => whepWait = value;
    }

    public TimeSpan IngestCandidateGrace { get; set; } = TimeSpan.FromMilliseconds(750);

    public int IngestCapacity { get; set; } = 32;

    public bool ServesIngest =>
        IsConfigured && IngestAddress is not null && !string.IsNullOrEmpty(IngestSecret);

    public bool IsConfigured =>
        Enabled && ControlAddress is not null && SignallingAddress is not null && !string.IsNullOrEmpty(Username);

    public Uri? RemuxAddress { get; set; }

    public Uri? RtspAddress { get; set; }

    public string? EncoderHardware { get; set; }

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
