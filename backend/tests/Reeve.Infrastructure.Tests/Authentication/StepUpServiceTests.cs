using Reeve.Infrastructure.Configuration.Managed;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using OtpNet;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Xunit;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class StepUpServiceTests
{
    [Fact]
    public async Task Begin_offers_only_the_factors_the_account_can_actually_use()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 0);

        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.DisableTwoFactor, StepUpFixture.Verifier);

        begin.AvailableMethods.Should().BeEquivalentTo(["totp"]);
    }

    [Fact]
    public async Task A_valid_backup_code_mints_a_token()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.RegenerateBackupCodes, StepUpFixture.Verifier);

        var token = await fixture.Service.VerifyBackupCodeAsync(
            fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, fixture.RawBackupCodes[0]);

        token.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_wrong_backup_code_mints_nothing()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.RegenerateBackupCodes, StepUpFixture.Verifier);

        var token = await fixture.Service.VerifyBackupCodeAsync(
            fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, "ZZZZZ-ZZZZZ");

        token.Should().BeNull();
    }

    [Fact]
    public async Task The_minted_token_carries_the_purpose_the_challenge_was_begun_with()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);

        var forRegenerate = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.RegenerateBackupCodes, StepUpFixture.Verifier);
        var tokenA = await fixture.Service.VerifyBackupCodeAsync(
            fixture.UserId, forRegenerate.ChallengeToken, StepUpFixture.Verifier, fixture.RawBackupCodes[0]);

        (await fixture.Store.TryRedeemAsync(tokenA!, fixture.UserId, StepUpPurpose.DisableTwoFactor)).Should().BeFalse(
            "a token begun for RegenerateBackupCodes must not authorise disabling 2FA");

        var again = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.RegenerateBackupCodes, StepUpFixture.Verifier);
        var tokenB = await fixture.Service.VerifyBackupCodeAsync(
            fixture.UserId, again.ChallengeToken, StepUpFixture.Verifier, fixture.RawBackupCodes[1]);

        (await fixture.Store.TryRedeemAsync(tokenB!, fixture.UserId, StepUpPurpose.RegenerateBackupCodes)).Should().BeTrue(
            "and it must authorise the purpose it was actually begun with");
    }

    [Fact]
    public async Task A_valid_totp_code_mints_a_token()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.DisableTwoFactor, StepUpFixture.Verifier);

        var token = await fixture.Service.VerifyTotpAsync(
            fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, fixture.CurrentTotpCode());

        token.Should().NotBeNullOrEmpty();
        (await fixture.Store.TryRedeemAsync(token!, fixture.UserId, StepUpPurpose.DisableTwoFactor)).Should().BeTrue();
    }

    [Fact]
    public async Task A_challenge_begun_by_another_user_mints_nothing()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.RegenerateBackupCodes, StepUpFixture.Verifier);

        var token = await fixture.Service.VerifyBackupCodeAsync(
            Guid.NewGuid(), begin.ChallengeToken, StepUpFixture.Verifier, fixture.RawBackupCodes[0]);

        token.Should().BeNull();
    }

    [Fact]
    public async Task A_challenge_owned_by_another_user_is_not_answerable_with_your_own_valid_backup_code()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var someoneElsesChallenge = await fixture.ChallengeStore.CreateChallengeAsync(
            Guid.NewGuid(), "step_up:DisableTwoFactor", ChallengeBinding.Compute(StepUpFixture.Verifier));

        var token = await fixture.Service.VerifyBackupCodeAsync(
            fixture.UserId, someoneElsesChallenge, StepUpFixture.Verifier, fixture.RawBackupCodes[0]);

        token.Should().BeNull();
    }

    [Fact]
    public async Task A_challenge_owned_by_another_user_is_not_answerable_with_your_own_valid_totp_code()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var someoneElsesChallenge = await fixture.ChallengeStore.CreateChallengeAsync(
            Guid.NewGuid(), "step_up:DisableTwoFactor", ChallengeBinding.Compute(StepUpFixture.Verifier));

        var token = await fixture.Service.VerifyTotpAsync(
            fixture.UserId, someoneElsesChallenge, StepUpFixture.Verifier, fixture.CurrentTotpCode());

        token.Should().BeNull();
    }

    [Fact]
    public async Task Answering_another_users_challenge_does_not_destroy_it()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var someoneElsesChallenge = await fixture.ChallengeStore.CreateChallengeAsync(
            Guid.NewGuid(), "step_up:DisableTwoFactor", ChallengeBinding.Compute(StepUpFixture.Verifier));

        for (var attempt = 0; attempt < 6; attempt++)
        {
            (await fixture.Service.VerifyBackupCodeAsync(
                fixture.UserId, someoneElsesChallenge, StepUpFixture.Verifier, fixture.RawBackupCodes[0]))
                .Should().BeNull();
        }

        (await fixture.ChallengeStore.PeekAsync(someoneElsesChallenge)).Should().NotBeNull(
            "a stranger's six attempts must not have consumed the owner's attempt budget");
    }

    [Fact]
    public async Task A_challenge_owned_by_another_user_reaches_neither_WebAuthn_door()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var someoneElsesChallenge = await fixture.ChallengeStore.CreateChallengeAsync(
            Guid.NewGuid(), "step_up:RevokeCredential", ChallengeBinding.Compute(StepUpFixture.Verifier));
        fixture.WebAuthn
            .BeginAssertionAsync(someoneElsesChallenge, StepUpFixture.Verifier, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new WebAuthnBeginAssertionResult(someoneElsesChallenge, "{\"allowCredentials\":[]}"));
        fixture.WebAuthn
            .VerifyAssertionAsync(someoneElsesChallenge, StepUpFixture.Verifier, Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new WebAuthnVerifyAssertionResult(fixture.UserId, "webauthn"));

        (await fixture.Service.BeginWebAuthnAsync(
            fixture.UserId, someoneElsesChallenge, StepUpFixture.Verifier)).Should().BeNull();
        await fixture.WebAuthn.DidNotReceive().BeginAssertionAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

        (await fixture.Service.VerifyWebAuthnAsync(
            fixture.UserId, someoneElsesChallenge, StepUpFixture.Verifier, "{}")).Should().BeNull();
    }

    [Fact]
    public async Task A_challenge_store_whose_Resolve_disagrees_with_its_Peek_mints_nothing()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var challengeStore = Substitute.For<ITotpChallengeStore>();
        const string token = "peek-says-mine-resolve-says-theirs";
        challengeStore.PeekAsync(token).Returns(new TotpChallengeResolution(
            fixture.UserId, "step_up:DisableTwoFactor", false, ChallengeBinding.Compute(StepUpFixture.Verifier)));
        challengeStore.ResolveAsync(token).Returns(new TotpChallengeResolution(
            Guid.NewGuid(), "step_up:DisableTwoFactor", false, ChallengeBinding.Compute(StepUpFixture.Verifier)));
        challengeStore.InvalidateAsync(token).Returns(true);

        var minted = await fixture.ServiceOver(challengeStore).VerifyBackupCodeAsync(
            fixture.UserId, token, StepUpFixture.Verifier, fixture.RawBackupCodes[0]);

        minted.Should().BeNull();
    }

    [Fact]
    public async Task A_challenge_token_from_an_ordinary_login_mints_nothing()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var loginChallenge = await fixture.ChallengeStore.CreateChallengeAsync(fixture.UserId, "password", ChallengeBinding.Compute(StepUpFixture.Verifier));

        var token = await fixture.Service.VerifyBackupCodeAsync(
            fixture.UserId, loginChallenge, StepUpFixture.Verifier, fixture.RawBackupCodes[0]);

        token.Should().BeNull();
    }

    [Fact]
    public async Task An_out_of_range_purpose_on_the_challenge_mints_nothing()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var forged = await fixture.ChallengeStore.CreateChallengeAsync(fixture.UserId, "step_up:99", ChallengeBinding.Compute(StepUpFixture.Verifier));

        var token = await fixture.Service.VerifyBackupCodeAsync(
            fixture.UserId, forged, StepUpFixture.Verifier, fixture.RawBackupCodes[0]);

        token.Should().BeNull();
    }

    [Fact]
    public async Task A_verify_that_presents_no_binding_verifier_mints_nothing()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(
            fixture.UserId, StepUpPurpose.DisableTwoFactor, StepUpFixture.Verifier);

        var token = await fixture.Service.VerifyBackupCodeAsync(
            fixture.UserId, begin.ChallengeToken, null, fixture.RawBackupCodes[0]);

        token.Should().BeNull();
    }

    [Fact]
    public async Task A_verify_that_presents_the_wrong_binding_verifier_mints_nothing_and_spends_no_attempt()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(
            fixture.UserId, StepUpPurpose.DisableTwoFactor, StepUpFixture.Verifier);

        for (var attempt = 0; attempt < 6; attempt++)
        {
            (await fixture.Service.VerifyBackupCodeAsync(
                fixture.UserId, begin.ChallengeToken, "not-the-verifier", fixture.RawBackupCodes[0]))
                .Should().BeNull();
        }

        var token = await fixture.Service.VerifyBackupCodeAsync(
            fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, fixture.RawBackupCodes[0]);

        token.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_verified_assertion_mints_a_token_carrying_the_challenge_purpose()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.RevokeCredential, StepUpFixture.Verifier);
        fixture.WebAuthn
            .VerifyAssertionAsync(begin.ChallengeToken, StepUpFixture.Verifier, Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new WebAuthnVerifyAssertionResult(fixture.UserId, "webauthn"));

        var token = await fixture.Service.VerifyWebAuthnAsync(
            fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, "{}");

        token.Should().NotBeNullOrEmpty();
        (await fixture.Store.TryRedeemAsync(token!, fixture.UserId, StepUpPurpose.RevokeCredential)).Should().BeTrue(
            "the purpose must survive the assertion round trip exactly as it does the TOTP one");
    }

    [Fact]
    public async Task An_assertion_that_resolves_a_DIFFERENT_user_mints_nothing()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.DisableTwoFactor, StepUpFixture.Verifier);
        fixture.WebAuthn
            .VerifyAssertionAsync(begin.ChallengeToken, StepUpFixture.Verifier, Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new WebAuthnVerifyAssertionResult(Guid.NewGuid(), "webauthn"));

        var token = await fixture.Service.VerifyWebAuthnAsync(
            fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, "{}");

        token.Should().BeNull();
    }

    [Fact]
    public async Task A_failed_assertion_mints_nothing()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.DisableTwoFactor, StepUpFixture.Verifier);
        fixture.WebAuthn
            .VerifyAssertionAsync(begin.ChallengeToken, StepUpFixture.Verifier, Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WebAuthnVerificationException("signature_invalid"));

        var token = await fixture.Service.VerifyWebAuthnAsync(
            fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, "{}");

        token.Should().BeNull();
    }

    [Fact]
    public async Task A_user_verification_failure_is_NOT_swallowed_into_the_blanket_refusal()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.DisableTwoFactor, StepUpFixture.Verifier);
        fixture.WebAuthn
            .VerifyAssertionAsync(begin.ChallengeToken, StepUpFixture.Verifier, Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WebAuthnVerificationException("user_verification_required"));

        var escaped = await FluentActions
            .Awaiting(() => fixture.Service.VerifyWebAuthnAsync(
                fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, "{}"))
            .Should().ThrowAsync<WebAuthnVerificationException>();

        escaped.Which.Reason.Should().Be("user_verification_required");

        await fixture.Audit.Received(1).WriteAsync(
            Arg.Is<AppAuditEntry>(e => e.Action == "auth.step_up.failure"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_login_challenge_never_reaches_the_assertion_machinery()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var loginChallenge = await fixture.ChallengeStore.CreateChallengeAsync(
            fixture.UserId, "password", ChallengeBinding.Compute(StepUpFixture.Verifier));

        var options = await fixture.Service.BeginWebAuthnAsync(
            fixture.UserId, loginChallenge, StepUpFixture.Verifier);

        options.Should().BeNull();
        await fixture.WebAuthn.DidNotReceive().BeginAssertionAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Begin_webauthn_spends_no_attempt_on_the_challenge()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.DisableTwoFactor, StepUpFixture.Verifier);
        fixture.WebAuthn
            .BeginAssertionAsync(begin.ChallengeToken, StepUpFixture.Verifier, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new WebAuthnBeginAssertionResult(begin.ChallengeToken, "{\"allowCredentials\":[]}"));

        for (var attempt = 0; attempt < 7; attempt++)
        {
            (await fixture.Service.BeginWebAuthnAsync(fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier))
                .Should().NotBeNull();
        }

        (await fixture.Service.VerifyBackupCodeAsync(
            fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, fixture.RawBackupCodes[0]))
            .Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("backup_code")]
    [InlineData("provider")]
    public async Task Of_two_proofs_answering_one_challenge_at_once_only_one_mints(string door)
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.DisableTwoFactor, StepUpFixture.Verifier);
        string? rivalToken = null;
        var racing = new RivalBeforeConsume(fixture.ChallengeStore, async () =>
            rivalToken = await fixture.Service.VerifyBackupCodeAsync(
                fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, fixture.RawBackupCodes[1]));
        var service = fixture.ServiceOver(racing);

        var minted = door switch
        {
            "totp" => await service.VerifyTotpAsync(
                fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, fixture.CurrentTotpCode()),
            "backup_code" => await service.VerifyBackupCodeAsync(
                fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, fixture.RawBackupCodes[0]),
            _ => await service.MintAfterProviderProofAsync(
                fixture.UserId, StepUpFixture.TrustedProviderId, nameof(StepUpPurpose.DisableTwoFactor), begin.ChallengeToken, StepUpFixture.Verifier),
        };

        racing.Fired.Should().BeTrue();
        rivalToken.Should().NotBeNullOrEmpty();
        minted.Should().BeNull("the rival already turned the challenge into a step-up token");
    }

    private static SignInMethodSnapshot LinkedTo(Guid providerId) =>
        new(false, [new UsableProviderLink(Guid.NewGuid(), providerId, "IdP", "https://idp.example", "subject")]);

    [Fact]
    public async Task A_provider_that_does_not_stand_in_for_the_second_factor_is_not_offered_to_an_account_that_owns_one()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        fixture.SignInMethods.ReadAsync(fixture.UserId, Arg.Any<CancellationToken>())
            .Returns(LinkedTo(StepUpFixture.UntrustedProviderId));

        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.AddFactor, StepUpFixture.Verifier);

        begin.AvailableMethods.Should().Contain("totp").And.NotContain("provider").And.NotContain("password");
        (await fixture.Service.BeginProviderAsync(fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier))
            .Should().BeNull("a provider sign-in that asks for the account's factor at login cannot replace it at step-up");
    }

    [Fact]
    public async Task A_provider_proof_does_not_mint_for_an_account_with_a_factor_unless_the_provider_stands_in_for_it()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.DisableTwoFactor, StepUpFixture.Verifier);

        var minted = await fixture.Service.MintAfterProviderProofAsync(
            fixture.UserId, StepUpFixture.UntrustedProviderId, nameof(StepUpPurpose.DisableTwoFactor), begin.ChallengeToken, StepUpFixture.Verifier);

        minted.Should().BeNull();
        await fixture.Audit.Received().WriteAsync(
            Arg.Is<AppAuditEntry>(entry => entry.Action == "auth.step_up.failure"), Arg.Any<CancellationToken>());
        (await fixture.Service.VerifyTotpAsync(fixture.UserId, begin.ChallengeToken, StepUpFixture.Verifier, fixture.CurrentTotpCode()))
            .Should().NotBeNullOrEmpty("the refused provider proof leaves the challenge for the account's own factor");
    }

    [Fact]
    public async Task A_provider_that_stands_in_for_the_second_factor_is_offered_and_mints_like_at_sign_in()
    {
        await using var fixture = await StepUpFixture.WithConfirmedTotpAsync(unusedBackupCodes: 3);
        fixture.SignInMethods.ReadAsync(fixture.UserId, Arg.Any<CancellationToken>())
            .Returns(LinkedTo(StepUpFixture.TrustedProviderId));

        var begin = await fixture.Service.BeginAsync(fixture.UserId, StepUpPurpose.DisableTwoFactor, StepUpFixture.Verifier);
        begin.AvailableMethods.Should().Contain("provider").And.NotContain("password");

        (await fixture.Service.MintAfterProviderProofAsync(
                fixture.UserId, StepUpFixture.TrustedProviderId, nameof(StepUpPurpose.DisableTwoFactor), begin.ChallengeToken, StepUpFixture.Verifier))
            .Should().NotBeNullOrEmpty("the operator trusts that provider's own authentication in place of the factor");
    }

    private sealed class StepUpFixture : IAsyncDisposable
    {
        public const string Verifier = "step-up-fixture-binding-verifier";

        /// <summary>A provider whose sign-in stands in for the second factor (<c>SkipTwoFactor</c>).</summary>
        public static readonly Guid TrustedProviderId = Guid.Parse("5d1f0c4e-7a0b-4d8e-9f53-1a2b3c4d5e6f");

        /// <summary>A provider whose sign-in still asks for the account's own second factor.</summary>
        public static readonly Guid UntrustedProviderId = Guid.Parse("8c2e1b7a-3f4d-4e5a-b6c7-d8e9f0a1b2c3");

        public ISignInMethodReader SignInMethods => signInMethodReader;

        private readonly ReeveDbContext dbContext;
        private readonly MemoryCache cache;
        private readonly byte[] totpSecret;
        private readonly ITotpService totpService;
        private readonly IBackupCodeService backupCodeService;
        private readonly IAuditWriter auditWriter;

        private readonly ISignInMethodReader signInMethodReader;
        private readonly IPasswordVerifier passwordVerifier;
        private readonly IAuthService authService;

        private StepUpFixture(
            ReeveDbContext dbContext,
            MemoryCache cache,
            ITotpChallengeStore challengeStore,
            IStepUpTokenStore store,
            IStepUpService service,
            IWebAuthnService webAuthn,
            ITotpService totpService,
            IBackupCodeService backupCodeService,
            IAuditWriter auditWriter,
            ISignInMethodReader signInMethodReader,
            IPasswordVerifier passwordVerifier,
            IAuthService authService,
            Guid userId,
            IReadOnlyList<string> rawBackupCodes,
            byte[] totpSecret)
        {
            this.dbContext = dbContext;
            this.cache = cache;
            this.totpSecret = totpSecret;
            this.totpService = totpService;
            this.backupCodeService = backupCodeService;
            this.auditWriter = auditWriter;
            this.signInMethodReader = signInMethodReader;
            this.passwordVerifier = passwordVerifier;
            this.authService = authService;
            ChallengeStore = challengeStore;
            Store = store;
            Service = service;
            WebAuthn = webAuthn;
            UserId = userId;
            RawBackupCodes = rawBackupCodes;
        }

        public IStepUpService ServiceOver(ITotpChallengeStore challengeStore) =>
            new StepUpService(
                challengeStore, Store, totpService, backupCodeService, WebAuthn, auditWriter,
                signInMethodReader, passwordVerifier, authService);

        public IStepUpService Service { get; }

        public IWebAuthnService WebAuthn { get; }

        public IStepUpTokenStore Store { get; }

        public IAuditWriter Audit => auditWriter;

        public ITotpChallengeStore ChallengeStore { get; }

        public Guid UserId { get; }

        public IReadOnlyList<string> RawBackupCodes { get; }

        public string CurrentTotpCode() =>
            new Totp(totpSecret, step: 30, OtpHashMode.Sha1, totpSize: 6)
                .ComputeTotp(DateTime.UtcNow)
                .PadLeft(6, '0');

        public static async Task<StepUpFixture> WithConfirmedTotpAsync(int unusedBackupCodes)
        {
            var options = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;
            var dbContext = new ReeveDbContext(options);

            var userId = Guid.NewGuid();
            dbContext.Users.Add(new User(userId, "stepup_user", "Step Up User", "stepup@test.local", UserStatus.Active, false));
            await dbContext.SaveChangesAsync();

            var clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
            var auditWriter = Substitute.For<IAuditWriter>();

            var encryptor = new TotpSecretEncryptor(new EphemeralDataProtectionProvider());
            var totpSecret = RandomNumberGenerator.GetBytes(20);

            var enrollment = UserTotpEnrollment.Create(
                Guid.NewGuid(), userId, encryptor.Encrypt(totpSecret), DateTimeOffset.UtcNow);
            enrollment.Confirm(DateTimeOffset.UtcNow);
            dbContext.UserTotpEnrollments.Add(enrollment);
            await dbContext.SaveChangesAsync();

            var backupCodeService = CheapHashing.BackupCodes(dbContext, clock);
            var minted = await backupCodeService.EnsureCodesAsync(userId);

            foreach (var spent in minted.Take(minted.Count - unusedBackupCodes))
            {
                (await backupCodeService.TryConsumeAsync(userId, spent)).Should().BeTrue();
            }

            var remaining = minted.Skip(minted.Count - unusedBackupCodes).ToArray();

            var cache = new MemoryCache(new MemoryCacheOptions());
            var challengeStore = new InMemoryTotpChallengeStore(cache);
            var tokenStore = new InMemoryStepUpTokenStore(clock);

            var webAuthnService = Substitute.For<IWebAuthnService>();
            webAuthnService.HasActiveCredentialsAsync(userId, Arg.Any<CancellationToken>()).Returns(false);

            var totpService = new TotpService(
                dbContext,
                encryptor,
                challengeStore,
                CheapHashing.Passwords(),
                clock,
                auditWriter,
                backupCodeService,
                webAuthnService,
                DeploymentCapabilities.All,
                LoginAttemptGates.InMemory(clock),
                NullLogger<TotpService>.Instance);

            var signInMethodReader = Substitute.For<ISignInMethodReader>();
            signInMethodReader.ReadAsync(userId, Arg.Any<CancellationToken>())
                .Returns(new SignInMethodSnapshot(false, []));
            var passwordVerifier = Substitute.For<IPasswordVerifier>();
            var authService = Substitute.For<IAuthService>();
            authService.CanForceReauthenticationAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
            authService.ProviderStandsInForSecondFactorAsync(TrustedProviderId, Arg.Any<CancellationToken>()).Returns(true);

            var service = new StepUpService(
                challengeStore, tokenStore, totpService, backupCodeService, webAuthnService, auditWriter,
                signInMethodReader, passwordVerifier, authService);

            return new StepUpFixture(
                dbContext, cache, challengeStore, tokenStore, service, webAuthnService,
                totpService, backupCodeService, auditWriter, signInMethodReader, passwordVerifier,
                authService, userId, remaining, totpSecret);
        }

        public async ValueTask DisposeAsync()
        {
            cache.Dispose();
            await dbContext.DisposeAsync();
        }
    }
}
