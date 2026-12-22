using Reeve.Infrastructure.Configuration.Managed;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Fido2NetLib;
using Fido2NetLib.Objects;
using AssertionOptions = Fido2NetLib.AssertionOptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Xunit;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class WebAuthnAndroidOriginTests
{
    private const string RpId = "reeve.test.local";
    private const string WebOrigin = "https://reeve.test.local";

    private const string OfficialReleaseOrigin = "android:apk-key-hash:zckLGr8-H7Zqz3e1hHIXwUL8yMLIfehD9cabpgRI5ko";

    private const string DebugOrigin = "android:apk-key-hash:SsmtGSgeuOmQLZyQMNaSkW76j0dyifByYI9ab3eu_Pk";

    private const string ForeignOrigin = "android:apk-key-hash:TTTTGSgeuOmQLZyQMNaSkW76j0dyifByYI9ab3eu_Pk";

    [Fact]
    public async Task An_assertion_from_an_unlisted_android_origin_is_refused_with_origin_not_allowed()
    {
        var harness = await ArrangeAsync(DebugOrigin);

        var act = async () => await harness.Service.VerifyAssertionAsync(
            harness.ParentChallengeToken, harness.Verifier, BuildAssertionJson(harness.UserId, harness.CredentialId, ForeignOrigin));

        (await act.Should().ThrowAsync<WebAuthnVerificationException>())
            .Which.Reason.Should().Be("origin_not_allowed",
                "the Debug APK's signing certificate produces a different apk-key-hash than the Release one, and the "
                + "operator needs to be told THAT rather than being handed a generic signature failure");
    }

    [Fact]
    public async Task The_refusal_records_the_origin_that_was_actually_received_and_the_ones_that_would_have_worked()
    {
        var harness = await ArrangeAsync(DebugOrigin);

        await harness.Service.Invoking(s => s.VerifyAssertionAsync(
                harness.ParentChallengeToken, harness.Verifier, BuildAssertionJson(harness.UserId, harness.CredentialId, ForeignOrigin)))
            .Should().ThrowAsync<WebAuthnVerificationException>();

        var row = SingleAuditRow(harness.AuditWriter);
        row.Action.Should().Be("auth.webauthn.assertion.failed");
        row.ActorUserId.Should().Be(harness.UserId);

        var metadata = MetadataOf(row);
        metadata.GetProperty("reason").GetString().Should().Be("origin_not_allowed");
        metadata.GetProperty("phase").GetString().Should().Be("assertion");
        metadata.GetProperty("receivedOrigin").GetString().Should().Be(ForeignOrigin);
        metadata.GetProperty("allowedAndroidOrigins").EnumerateArray()
            .Select(element => element.GetString())
            .Should().BeEquivalentTo([DebugOrigin, OfficialReleaseOrigin]);
    }

    [Fact]
    public async Task A_case_mangled_android_origin_is_refused()
    {
        var harness = await ArrangeAsync(DebugOrigin);

        var act = async () => await harness.Service.VerifyAssertionAsync(
            harness.ParentChallengeToken, harness.Verifier,
            BuildAssertionJson(harness.UserId, harness.CredentialId, DebugOrigin.ToLowerInvariant()));

        (await act.Should().ThrowAsync<WebAuthnVerificationException>())
            .Which.Reason.Should().Be("origin_not_allowed",
                "base64url is case-significant, so a hash that differs only in case is a different certificate — "
                + "Fido2NetLib compares these case-insensitively and would have let it through");
    }

    [Fact]
    public async Task A_listed_android_origin_gets_past_the_gate()
    {
        var harness = await ArrangeAsync(DebugOrigin, ForeignOrigin);

        var act = async () => await harness.Service.VerifyAssertionAsync(
            harness.ParentChallengeToken, harness.Verifier, BuildAssertionJson(harness.UserId, harness.CredentialId, DebugOrigin));

        (await act.Should().ThrowAsync<WebAuthnVerificationException>())
            .Which.Reason.Should().NotBe("origin_not_allowed",
                "listing BOTH the Debug and the Release origin is exactly how a developer is meant to run this");
    }

    [Fact]
    public async Task The_official_released_app_gets_past_the_gate_on_a_host_that_configured_nothing_but_RpId()
    {
        var harness = await ArrangeAsync(configuredOrigins: [], includeWebOrigin: false);

        var act = async () => await harness.Service.VerifyAssertionAsync(
            harness.ParentChallengeToken, harness.Verifier,
            BuildAssertionJson(harness.UserId, harness.CredentialId, ReeveAndroidApp.ReleaseOrigin));

        (await act.Should().ThrowAsync<WebAuthnVerificationException>())
            .Which.Reason.Should().NotBe("origin_not_allowed",
                "the point is that installing the official APK and configuring nothing but RpId works");
    }

    [Fact]
    public async Task A_web_origin_is_left_entirely_to_Fido2NetLib()
    {
        var harness = await ArrangeAsync(DebugOrigin);

        var act = async () => await harness.Service.VerifyAssertionAsync(
            harness.ParentChallengeToken, harness.Verifier,
            BuildAssertionJson(harness.UserId, harness.CredentialId, "https://some-other-host.example"));

        (await act.Should().ThrowAsync<WebAuthnVerificationException>())
            .Which.Reason.Should().NotBe("origin_not_allowed",
                "the Android gate must not change how a browser origin is judged — that path is unchanged");
    }

    [Fact]
    public async Task An_unbound_caller_is_still_refused_for_the_BINDING_even_when_its_origin_is_also_wrong()
    {
        var harness = await ArrangeAsync(DebugOrigin);

        var act = async () => await harness.Service.VerifyAssertionAsync(
            harness.ParentChallengeToken,
            NewVerifier(),
            BuildAssertionJson(harness.UserId, harness.CredentialId, ForeignOrigin));

        (await act.Should().ThrowAsync<WebAuthnVerificationException>())
            .Which.Reason.Should().Be("expired_challenge",
                "an unbound caller must learn nothing about the origin allow-list; the binding gate answers first");

        var row = SingleAuditRow(harness.AuditWriter);
        MetadataOf(row).GetProperty("reason").GetString().Should().Be("binding_mismatch",
            "the audit must record WHY it was refused, and it was refused for the binding, not the origin");
    }

    [Fact]
    public async Task An_origin_refusal_does_not_spend_the_single_shot_assertion_challenge()
    {
        var harness = await ArrangeAsync(DebugOrigin);

        await harness.Service.Invoking(s => s.VerifyAssertionAsync(
                harness.ParentChallengeToken, harness.Verifier, BuildAssertionJson(harness.UserId, harness.CredentialId, ForeignOrigin)))
            .Should().ThrowAsync<WebAuthnVerificationException>();

        (await harness.ChallengeStore.ConsumeAssertionChallengeAsync(harness.ParentChallengeToken)).Should().NotBeNull(
            "the refusal must land BEFORE the single-shot consume, exactly as the binding refusal does");
    }

    [Fact]
    public async Task An_enrollment_from_an_unlisted_android_origin_is_refused_and_audited_as_enrollment()
    {
        var harness = await ArrangeAsync(DebugOrigin);
        var begin = await harness.Service.BeginEnrollmentAsync(harness.UserId, "Pixel");

        var act = async () => await harness.Service.FinishEnrollmentAsync(
            harness.UserId, begin.EnrollmentChallengeToken, BuildAttestationJson(ForeignOrigin));

        (await act.Should().ThrowAsync<WebAuthnVerificationException>())
            .Which.Reason.Should().Be("origin_not_allowed");

        var metadata = MetadataOf(SingleAuditRow(harness.AuditWriter));
        metadata.GetProperty("phase").GetString().Should().Be("enrollment",
            "the operator has to be able to tell which ceremony produced the row — the two fail for the same reason "
            + "but at opposite ends of a passkey's life");
        metadata.GetProperty("receivedOrigin").GetString().Should().Be(ForeignOrigin);
    }

    [Fact]
    public async Task Enrolment_options_ask_for_a_discoverable_credential_by_default()
    {
        var harness = await ArrangeAsync(OfficialReleaseOrigin);

        var begin = await harness.Service.BeginEnrollmentAsync(harness.UserId, "Pixel 8");

        ReadResidentKey(begin.OptionsJson).Should().Be("preferred",
            "'preferred' lets a phone create a discoverable passkey and still lets a roaming security key "
            + "create a non-discoverable one; the assertion path is unchanged either way because it always "
            + "runs from an explicit allowCredentials list");
    }

    [Fact]
    public async Task An_operator_can_restore_the_discouraged_resident_key_requirement()
    {
        var harness = await ArrangeAsync(WebAuthnResidentKeyRequirement.Discouraged, OfficialReleaseOrigin);

        var begin = await harness.Service.BeginEnrollmentAsync(harness.UserId, "YubiKey");

        ReadResidentKey(begin.OptionsJson).Should().Be("discouraged");
    }

    [Fact]
    public async Task A_host_that_demands_a_discoverable_credential_says_so_on_the_wire()
    {
        var harness = await ArrangeAsync(WebAuthnResidentKeyRequirement.Required, OfficialReleaseOrigin);

        var begin = await harness.Service.BeginEnrollmentAsync(harness.UserId, "Managed phone");

        ReadResidentKey(begin.OptionsJson).Should().Be("required");
    }

    private static string ReadResidentKey(string optionsJson)
    {
        using var document = JsonDocument.Parse(optionsJson);
        return document.RootElement
            .GetProperty("authenticatorSelection")
            .GetProperty("residentKey")
            .GetString()!;
    }

    private sealed record Harness(
        WebAuthnService Service,
        Guid UserId,
        byte[] CredentialId,
        IAuditWriter AuditWriter,
        InMemoryWebAuthnChallengeStore ChallengeStore,
        string ParentChallengeToken,
        string Verifier);

    private static Task<Harness> ArrangeAsync(params string[] configuredOrigins) =>
        ArrangeAsync(configuredOrigins, includeWebOrigin: true);

    private static Task<Harness> ArrangeAsync(WebAuthnResidentKeyRequirement residentKey, params string[] configuredOrigins) =>
        ArrangeAsync(configuredOrigins, includeWebOrigin: true, residentKey);

    private static async Task<Harness> ArrangeAsync(
        string[] configuredOrigins,
        bool includeWebOrigin,
        WebAuthnResidentKeyRequirement? residentKey = null)
    {
        var dbContextOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        var dbContext = new ReeveDbContext(dbContextOptions);

        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, "passkey_user", "Passkey User", "passkey@test.local", UserStatus.Active, false));

        var credentialId = RandomNumberGenerator.GetBytes(32);
        dbContext.UserWebAuthnCredentials.Add(UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: credentialId,
            publicKey: new byte[77],
            signCount: 0,
            aaGuid: null,
            transports: ["internal"],
            friendlyName: "Phone",
            attestationFormat: "none",
            userVerified: true,
            createdAtUtc: DateTimeOffset.UtcNow));
        dbContext.SaveChanges();

        var options = Options.Create(new WebAuthnOptions
        {
            RpId = RpId,
            RpName = "Reeve Test",
            AllowedOrigins = includeWebOrigin ? [WebOrigin, .. configuredOrigins] : [.. configuredOrigins],
            ChallengeTtlSeconds = 300,

            ResidentKeyRequirement = residentKey ?? new WebAuthnOptions().ResidentKeyRequirement,
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var challengeStore = new InMemoryWebAuthnChallengeStore(cache, options);
        var totpChallengeStore = new InMemoryTotpChallengeStore(cache);
        var auditWriter = Substitute.For<IAuditWriter>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);

        var service = new WebAuthnService(
            dbContext,
            challengeStore,
            totpChallengeStore,
            Substitute.For<IPasswordHasher>(),
            clock,
            auditWriter,
            new BackupCodeService(dbContext, clock, DeploymentCapabilities.All),
            DeploymentCapabilities.All,
            options);

        var verifier = NewVerifier();
        var parentToken = await totpChallengeStore.CreateChallengeAsync(userId, "password", ChallengeBinding.Compute(verifier));
        var assertionOptions = new AssertionOptions
        {
            Challenge = new byte[32],
            RpId = RpId,
            AllowCredentials = [new PublicKeyCredentialDescriptor(credentialId)],
            UserVerification = UserVerificationRequirement.Preferred,
        };
        await challengeStore.CreateAssertionChallengeAsync(parentToken, userId, "password", assertionOptions.ToJson());

        return new Harness(service, userId, credentialId, auditWriter, challengeStore, parentToken, verifier);
    }

    private static string NewVerifier() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string BuildClientDataJson(string type, string origin) =>
        JsonSerializer.Serialize(new
        {
            type,
            challenge = "AAAAAAAAAAAAAAAAAAAAAA",
            origin,
            androidPackageName = ReeveAndroidApp.PackageName,
        });

    private static string BuildAssertionJson(Guid userId, byte[] credentialId, string origin)
    {
        var response = new AuthenticatorAssertionRawResponse
        {
            Id = ToBase64Url(credentialId),
            RawId = credentialId,
            Type = PublicKeyCredentialType.PublicKey,
            Response = new AuthenticatorAssertionRawResponse.AssertionResponse
            {
                AuthenticatorData = new byte[37],
                Signature = new byte[64],
                ClientDataJson = System.Text.Encoding.UTF8.GetBytes(BuildClientDataJson("webauthn.get", origin)),
                UserHandle = userId.ToByteArray(),
            },
        };

        return JsonSerializer.Serialize(response);
    }

    private static string BuildAttestationJson(string origin)
    {
        var response = new AuthenticatorAttestationRawResponse
        {
            Id = ToBase64Url(RandomNumberGenerator.GetBytes(32)),
            RawId = RandomNumberGenerator.GetBytes(32),
            Type = PublicKeyCredentialType.PublicKey,
            Response = new AuthenticatorAttestationRawResponse.AttestationResponse
            {
                AttestationObject = new byte[16],
                ClientDataJson = System.Text.Encoding.UTF8.GetBytes(BuildClientDataJson("webauthn.create", origin)),
            },
        };

        return JsonSerializer.Serialize(response);
    }

    private static string ToBase64Url(byte[] value) =>
        Convert.ToBase64String(value).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static AppAuditEntry SingleAuditRow(IAuditWriter auditWriter)
    {
        var rows = auditWriter.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync))
            .Select(call => (AppAuditEntry)call.GetArguments()[0]!)
            .ToArray();

        rows.Should().HaveCount(1, "the refusal must write exactly one audit row and nothing else must");
        return rows[0];
    }

    private static JsonElement MetadataOf(AppAuditEntry entry)
    {
        entry.Metadata.Should().NotBeNull("an audit row with no metadata tells the operator nothing");
        return JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize<object>(entry.Metadata!));
    }
}
