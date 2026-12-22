using Reeve.Infrastructure.Configuration.Managed;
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
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Authentication;

internal sealed class WebAuthnFixture : IDisposable
{
    private const string RpIdValue = "uv.test.local";
    private const string OriginValue = "https://uv.test.local";
    private const string VerifierValue = "uv-test-verifier";

    private readonly InMemoryTotpChallengeStore totpChallengeStore;
    private readonly MemoryCache cache;
    private readonly ReeveDbContext dbContext;
    private readonly DbContextOptions<ReeveDbContext> dbOptions;

    private WebAuthnFixture(
        WebAuthnService sut,
        VirtualAuthenticator authenticator,
        ReeveDbContext dbContext,
        DbContextOptions<ReeveDbContext> dbOptions,
        InMemoryTotpChallengeStore totpChallengeStore,
        MemoryCache cache,
        Guid userId,
        string loginChallengeToken,
        string stepUpChallengeToken)
    {
        Sut = sut;
        Authenticator = authenticator;
        this.dbContext = dbContext;
        this.dbOptions = dbOptions;
        this.totpChallengeStore = totpChallengeStore;
        this.cache = cache;
        UserId = userId;
        LoginChallengeToken = loginChallengeToken;
        StepUpChallengeToken = stepUpChallengeToken;
    }

    public WebAuthnService Sut { get; }

    public VirtualAuthenticator Authenticator { get; }

    public Guid UserId { get; }

    public ITotpChallengeStore ChallengeStore => totpChallengeStore;

    public static string RpId => RpIdValue;

    public static string Origin => OriginValue;

    public static string Verifier => VerifierValue;

    public string LoginChallengeToken { get; }

    public string StepUpChallengeToken { get; }

    public static async Task<WebAuthnFixture> CreateWithRegisteredCredentialAsync(
        WebAuthnUserVerificationRequirement globalUv = WebAuthnUserVerificationRequirement.Preferred,
        Func<Task>? rivalBeforeConsume = null)
    {
        var dbOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        var dbContext = new ReeveDbContext(dbOptions);

        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, "uv_user", "UV User", "uv@test.local", UserStatus.Active, false));
        await dbContext.SaveChangesAsync();

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var auditWriter = Substitute.For<IAuditWriter>();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var totpChallengeStore = new InMemoryTotpChallengeStore(cache);

        var webAuthnOptions = Options.Create(new WebAuthnOptions
        {
            RpId = RpIdValue,
            RpName = "User Verification Tests",
            AllowedOrigins = [OriginValue],
            UserVerificationRequirement = globalUv,
            ChallengeTtlSeconds = 300,
        });

        var sut = new WebAuthnService(
            dbContext,
            new InMemoryWebAuthnChallengeStore(cache, webAuthnOptions),
            rivalBeforeConsume is null
                ? totpChallengeStore
                : new RivalBeforeConsume(totpChallengeStore, rivalBeforeConsume),
            new Pbkdf2PasswordHasher(),
            clock,
            auditWriter,
            new BackupCodeService(dbContext, clock, DeploymentCapabilities.All),
            DeploymentCapabilities.All,
            webAuthnOptions);

        var authenticator = new VirtualAuthenticator();
        var enrollment = await sut.BeginEnrollmentAsync(userId, "Virtual Key");
        var attestation = authenticator.CreateAttestationResponse(enrollment.OptionsJson, RpIdValue, OriginValue);
        await sut.FinishEnrollmentAsync(userId, enrollment.EnrollmentChallengeToken, attestation);

        return new WebAuthnFixture(
            sut,
            authenticator,
            dbContext,
            dbOptions,
            totpChallengeStore,
            cache,
            userId,
            await MintLoginChallengeAsync(totpChallengeStore, userId),
            await MintStepUpChallengeAsync(totpChallengeStore, userId));
    }

    public async Task<WebAuthnVerifyAssertionResult> AssertOnceAsync()
    {
        var token = await MintLoginChallengeAsync(totpChallengeStore, UserId);
        var begin = await Sut.BeginAssertionAsync(token, Verifier);
        var assertion = Authenticator.CreateAssertionResponse(begin.OptionsJson, RpId, Origin, userVerified: true);
        return await Sut.VerifyAssertionAsync(token, Verifier, assertion);
    }

    public async Task<long> SignCountAsync()
    {
        var credential = await dbContext.UserWebAuthnCredentials
            .AsNoTracking()
            .SingleAsync(c => c.UserId == UserId);
        return credential.SignCount;
    }

    public Task<WebAuthnBeginAssertionResult> BeginStepUpAssertionAsync() =>
        Sut.BeginAssertionAsync(StepUpChallengeToken, Verifier, requireUserVerification: true);

    public ReeveDbContext NewDbContext() => new(dbOptions);

    public void Dispose()
    {
        Authenticator.Dispose();
        dbContext.Dispose();
        cache.Dispose();
    }

    private static Task<string> MintLoginChallengeAsync(InMemoryTotpChallengeStore store, Guid userId) =>
        store.CreateChallengeAsync(userId, "password", ChallengeBinding.Compute(VerifierValue));

    private static Task<string> MintStepUpChallengeAsync(InMemoryTotpChallengeStore store, Guid userId) =>
        store.CreateChallengeAsync(
            userId,
            StepUpChallengeMarker.PrimaryMethodPrefix + StepUpPurpose.RegenerateBackupCodes,
            ChallengeBinding.Compute(VerifierValue));
}
