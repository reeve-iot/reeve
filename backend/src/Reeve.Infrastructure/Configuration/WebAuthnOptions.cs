using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class WebAuthnOptions
{
    public const string SectionName = "Authentication:WebAuthn";

    [Required(AllowEmptyStrings = false)]
    public string RpId { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string RpName { get; set; } = "Reeve System";

    [MinLength(1)]
    public string[] AllowedOrigins { get; set; } = [];

    public bool TrustOfficialAndroidApp { get; set; } = true;

    public WebAuthnAttestationPolicy AttestationPolicy { get; set; } = WebAuthnAttestationPolicy.None;

    public WebAuthnUserVerificationRequirement UserVerificationRequirement { get; set; }
        = WebAuthnUserVerificationRequirement.Preferred;

    public WebAuthnAuthenticatorAttachment AuthenticatorAttachment { get; set; }
        = WebAuthnAuthenticatorAttachment.Any;

    public WebAuthnSignCountStrictness SignCountStrictness { get; set; } = WebAuthnSignCountStrictness.Strict;

    public WebAuthnResidentKeyRequirement ResidentKeyRequirement { get; set; }
        = WebAuthnResidentKeyRequirement.Preferred;

    [Range(30, 3600)]
    public int ChallengeTtlSeconds { get; set; } = 300;
}

public enum WebAuthnAttestationPolicy
{
    None = 0,
    Direct = 1,
}

public enum WebAuthnUserVerificationRequirement
{
    Discouraged = 0,
    Preferred = 1,
    Required = 2,
}

public enum WebAuthnAuthenticatorAttachment
{
    Any = 0,
    Platform = 1,
    CrossPlatform = 2,
}

public enum WebAuthnSignCountStrictness
{
    Strict = 0,
    Warn = 1,
}

public enum WebAuthnResidentKeyRequirement
{
    Discouraged = 0,
    Preferred = 1,
    Required = 2,
}
