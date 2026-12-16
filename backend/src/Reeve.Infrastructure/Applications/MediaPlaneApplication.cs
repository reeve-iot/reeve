using Reeve.Workloads.Abstractions.Domain.DesiredSpec;

namespace Reeve.Infrastructure.Applications;

public static class MediaPlaneApplication
{
    public const string TypeId = "media-plane";

    public const string WorkloadId = "media-plane";

    public const string PasswordCredential = "media-plane-password";

    public const string PasswordEnv = "MTX_AUTHINTERNALUSERS_0_PASS";

    public const string Username = "reeve";

    public const int SignallingPort = 8889;

    public const int ControlPort = 9997;

    public const int RemuxPort = 1984;

    public const string ReadTimeoutParameter = "readTimeout";

    public const string EncoderParameter = "encoder";

    public const int DefaultReadTimeoutSeconds = 14;

    public static readonly Uri RtspAddress = new("rtsp://127.0.0.1:8554/");

    public static readonly IReadOnlyList<ProvisionedCredential> Provisioned = [new(PasswordCredential, PasswordEnv)];
}
