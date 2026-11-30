using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class WebAuthnOptionsValidatorTests
{
    private const string ValidHash = "SsmtGSgeuOmQLZyQMNaSkW76j0dyifByYI9ab3eu_Pk";
    private const string ValidAndroidOrigin = "android:apk-key-hash:" + ValidHash;

    private const string BareFingerprint =
        "4A:C9:AD:19:28:1E:B8:E9:90:2D:9C:90:30:D6:92:91:6E:FA:8F:47:72:89:F0:72:60:8F:5A:6F:77:AE:FC:F9";

    private const string ColonHexForm = "android:apk-key-hash:" + BareFingerprint;

    private const string LowercaseBareFingerprint =
        "4a:c9:ad:19:28:1e:b8:e9:90:2d:9c:90:30:d6:92:91:6e:fa:8f:47:72:89:f0:72:60:8f:5a:6f:77:ae:fc:f9";

    private static WebAuthnOptions Options(params string[] allowedOrigins) => new()
    {
        RpId = "reeve.example.com",
        RpName = "Reeve",
        AllowedOrigins = allowedOrigins,
    };

    [Fact]
    public void An_unconfigured_host_still_starts()
    {
        var result = new WebAuthnOptionsValidator().Validate(null, new WebAuthnOptions());

        result.Failed.Should().BeFalse(
            "WebAuthn is optional — an unconfigured host answers 503 webauthn_not_configured and keeps serving everything else");
    }

    [Fact]
    public void A_web_only_configuration_still_starts()
    {
        var result = new WebAuthnOptionsValidator().Validate(null, Options("https://reeve.example.com"));

        result.Failed.Should().BeFalse();
    }

    [Fact]
    public void A_correctly_encoded_android_origin_starts()
    {
        var result = new WebAuthnOptionsValidator().Validate(
            null,
            Options("https://reeve.example.com", ValidAndroidOrigin, "", "   "));

        result.Failed.Should().BeFalse("blank slots are the unset shape of the optional compose/Helm indices");
    }

    [Fact]
    public void A_missing_or_null_entried_origin_list_neither_throws_nor_fails()
    {
        var validator = new WebAuthnOptionsValidator();

        validator.Invoking(v => v.Validate(null, new WebAuthnOptions { RpId = "reeve.example.com", AllowedOrigins = null! }))
            .Should().NotThrow().Which.Failed.Should().BeFalse();

        validator.Invoking(v => v.Validate(null, Options(null!, "https://reeve.example.com")))
            .Should().NotThrow().Which.Failed.Should().BeFalse();
    }

    [Fact]
    public void The_colon_hex_form_keytool_prints_stops_the_host_and_says_so()
    {
        var result = new WebAuthnOptionsValidator().Validate(null, Options("https://reeve.example.com", ColonHexForm));

        result.Failed.Should().BeTrue(
            "this is THE likeliest operator mistake — assetlinks.json wants colon-hex, AllowedOrigins wants base64url");
        result.FailureMessage.Should().Contain("Authentication:WebAuthn:AllowedOrigins");
        result.FailureMessage.Should().Contain(ColonHexForm, "the operator must be told which value to fix");
        result.FailureMessage.Should().Contain("docs/architecture/security/authentication.md", "and where the correct commands live");
    }

    [Fact]
    public void Every_broken_android_origin_is_named_not_just_the_first()
    {
        var result = new WebAuthnOptionsValidator().Validate(
            null,
            Options("android:apk-key-hash:short", "android:apk-key-hash-sha256:x"));

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("android:apk-key-hash:short");
        result.FailureMessage.Should().Contain("android:apk-key-hash-sha256:x",
            "fixing one and restarting only to be told about the next is a needlessly slow loop");
    }

    [Theory]
    [InlineData(BareFingerprint)]
    [InlineData(LowercaseBareFingerprint)]
    public void A_bare_certificate_fingerprint_stops_the_host_and_says_so(string fingerprint)
    {
        var result = new WebAuthnOptionsValidator().Validate(null, Options(fingerprint));

        result.Failed.Should().BeTrue(
            "copying the value straight out of assetlinks.json is at least as likely as copying it WITH a scheme, "
            + "and unlike the prefixed form nothing caught it: the host booted clean, the bare string counted as a "
            + "configured WEB origin, https://<RpId> was therefore never derived, and the browser died on wrong_origin");

        result.FailureMessage.Should().Contain("Authentication:WebAuthn:AllowedOrigins");
        result.FailureMessage.Should().Contain(fingerprint, "the operator must be told WHICH value to fix");

        result.FailureMessage.Should().Contain(
            "certificate fingerprint",
            "the message must name the mistake, not just reject the string");
        result.FailureMessage.Should().Contain(
            "assetlinks.json",
            "and say where this encoding DOES belong");
        result.FailureMessage.Should().Contain(
            WebAuthnOriginPolicy.AndroidOriginPrefix,
            "and what the value should have been instead");
    }

    [Fact]
    public void A_bare_fingerprint_and_a_malformed_android_origin_are_reported_as_separate_named_faults()
    {
        var result = new WebAuthnOptionsValidator().Validate(
            null,
            Options("android:apk-key-hash:short", BareFingerprint));

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("android:apk-key-hash:short");
        result.FailureMessage.Should().Contain(BareFingerprint);
        result.FailureMessage.Should().Contain("certificate fingerprint");
    }

    [Fact]
    public void A_real_web_origin_is_never_mistaken_for_a_fingerprint()
    {
        var result = new WebAuthnOptionsValidator().Validate(
            null,
            Options("https://reeve.example.com", "http://127.0.0.1:5173", ValidAndroidOrigin));

        result.Failed.Should().BeFalse();
    }

    [Fact]
    public async Task Startup_refuses_a_bare_certificate_fingerprint_and_names_it()
    {
        using var provider = BuildValidatedHost(BareFingerprint);

        var act = () => StartupOptionsValidation.ValidateAsync(provider);

        var failure = (await act.Should().ThrowAsync<OptionsValidationException>(
                "a bare fingerprint is a mis-paste that would otherwise start the host and break "
                + "browser WebAuthn silently — it must stop the host like every other mis-encoding"))
            .Which;

        failure.Failures.Should().ContainSingle().Which.Should().Contain(
            BareFingerprint,
            "a host that refuses to start without naming the offending value is indistinguishable from a host that refuses for an unrelated reason");
    }

    [Fact]
    public async Task Startup_refuses_a_malformed_android_origin_and_names_it()
    {
        using var provider = BuildValidatedHost("https://reeve.example.com", ColonHexForm);

        var act = () => StartupOptionsValidation.ValidateAsync(provider);

        var failure = (await act.Should().ThrowAsync<OptionsValidationException>(
                "a mis-encoded Android origin must stop the host, not surface as a silent assertion failure months later"))
            .Which;
        failure.Failures.Should().ContainSingle().Which.Should().Contain(
            ColonHexForm,
            "a host that refuses to start without naming the offending value is indistinguishable from a host that refuses for an unrelated reason");
    }

    [Fact]
    public async Task Startup_accepts_a_well_formed_android_origin_and_an_unconfigured_host()
    {
        using var configured = BuildValidatedHost("https://reeve.example.com", ValidAndroidOrigin, "");
        using var unconfigured = BuildValidatedHost();

        await configured.Awaiting(sp => StartupOptionsValidation.ValidateAsync(sp)).Should().NotThrowAsync();

        await unconfigured.Awaiting(sp => StartupOptionsValidation.ValidateAsync(sp)).Should().NotThrowAsync();
    }

    private static ServiceProvider BuildValidatedHost(params string[] allowedOrigins)
    {
        var settings = new Dictionary<string, string?>();
        if (allowedOrigins.Length > 0)
        {
            settings["Authentication:WebAuthn:RpId"] = "reeve.example.com";
            for (var index = 0; index < allowedOrigins.Length; index++)
            {
                settings[$"Authentication:WebAuthn:AllowedOrigins:{index}"] = allowedOrigins[index];
            }
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IValidateOptions<WebAuthnOptions>, WebAuthnOptionsValidator>();
        services
            .AddOptions<WebAuthnOptions>()
            .Bind(configuration.GetSection(WebAuthnOptions.SectionName))
            .ValidateOnStart();

        return services.BuildServiceProvider();
    }
}
