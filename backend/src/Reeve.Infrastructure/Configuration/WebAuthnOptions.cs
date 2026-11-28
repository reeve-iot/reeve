using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class WebAuthnOptions
{
    public const string SectionName = "Authentication:WebAuthn";

    [Required(AllowEmptyStrings = false)]
    public string RpId { get; init; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string RpName { get; init; } = "Reeve System";

    [MinLength(1)]
    public string[] AllowedOrigins { get; init; } = [];

    public bool TrustOfficialAndroidApp { get; init; } = true;

    public WebAuthnAttestationPolicy AttestationPolicy { get; init; } = WebAuthnAttestationPolicy.None;

    public WebAuthnUserVerificationRequirement UserVerificationRequirement { get; init; }
        = WebAuthnUserVerificationRequirement.Preferred;

    public WebAuthnAuthenticatorAttachment AuthenticatorAttachment { get; init; }
        = WebAuthnAuthenticatorAttachment.Any;

    public WebAuthnSignCountStrictness SignCountStrictness { get; init; } = WebAuthnSignCountStrictness.Strict;

    public WebAuthnResidentKeyRequirement ResidentKeyRequirement { get; init; }
        = WebAuthnResidentKeyRequirement.Preferred;

    [Range(30, 3600)]
    public int ChallengeTtlSeconds { get; init; } = 300;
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
