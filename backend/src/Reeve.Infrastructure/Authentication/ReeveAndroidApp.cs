namespace Reeve.Infrastructure.Authentication;

public static class ReeveAndroidApp
{
    public const string PackageName = "dev.reeve_iot.mobile";

    public const string ReleaseCertificateSha256 =
        "CD:C9:0B:1A:BF:3E:1F:B6:6A:CF:77:B5:84:72:17:C1:42:FC:C8:C2:C8:7D:E8:43:F5:C6:9B:A6:04:48:E6:4A";

    public static readonly string ReleaseOrigin =
        WebAuthnOriginPolicy.AndroidOriginFromCertificateFingerprint(ReleaseCertificateSha256);
}
