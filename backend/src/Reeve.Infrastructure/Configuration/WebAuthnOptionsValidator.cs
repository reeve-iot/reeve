using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Configuration;

public sealed class WebAuthnOptionsValidator : IValidateOptions<WebAuthnOptions>
{
    public ValidateOptionsResult Validate(string? name, WebAuthnOptions options)
    {
        var failures = new List<string>();

        var malformed = WebAuthnOriginPolicy.FindMalformedAndroidOrigins(options.AllowedOrigins);
        if (malformed.Count > 0)
        {
            var offenders = string.Join(", ", malformed.Select(origin => $"'{origin}'"));
            failures.Add(
                $"Authentication:WebAuthn:AllowedOrigins contains {malformed.Count} malformed Android origin(s): {offenders}. "
                + $"An Android origin must be '{WebAuthnOriginPolicy.AndroidOriginPrefix}' followed by 43 base64url characters "
                + "(the unpadded SHA-256 of the APK signing certificate). The uppercase colon-separated hex that "
                + "`keytool -list -v` prints belongs in assetlinks.json, NOT here. Run mobile/tools/apk-key-hash.sh to "
                + "produce both forms — see docs/architecture/security/authentication.md, section 'Passkeys'.");
        }

        var fingerprints = WebAuthnOriginPolicy.FindBareCertificateFingerprints(options.AllowedOrigins);
        if (fingerprints.Count > 0)
        {
            var offenders = string.Join(", ", fingerprints.Select(origin => $"'{origin}'"));
            failures.Add(
                $"Authentication:WebAuthn:AllowedOrigins contains {fingerprints.Count} entr(y/ies) that are a SHA-256 "
                + $"certificate fingerprint rather than an origin: {offenders}. That colon-separated hex is the "
                + "assetlinks.json encoding of the signing certificate; AllowedOrigins wants the SAME 32 bytes as "
                + $"'{WebAuthnOriginPolicy.AndroidOriginPrefix}' followed by 43 unpadded base64url characters. Run "
                + "mobile/tools/apk-key-hash.sh, which prints both forms — see docs/architecture/security/authentication.md, section "
                + "'Passkeys'. This is refused rather than converted on purpose: the server will "
                + "not invent a trust grant for a signing certificate that nobody deliberately allowed here. Note that "
                + "the bad value also cost you browser WebAuthn, because a non-'android:' entry counts as a configured "
                + "web origin and suppresses the derived 'https://<RpId>'.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
