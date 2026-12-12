using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Users;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Household;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Users;

public sealed partial class OnboardingService(
    ReeveDbContext dbContext,
    Reeve.Infrastructure.Plugins.IDemoContentSeedRuns demoContentRuns,
    Reeve.Infrastructure.Plugins.IDemoContentPreflight demoContentPreflight,
    Reeve.Application.Auditing.IAuditWriter auditWriter,
    IConfigChangeWriter changeWriter,
    IFeatureConfig<HomeConfig> homeConfig,
    ISystemClock systemClock,
    ILogger<OnboardingService> logger) : IOnboardingService
{
    private static readonly Dictionary<string, (string Locale, string Currency)> LocaleSuggestions =
        new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["pl"] = ("pl-PL", "PLN"),
            ["pl-PL"] = ("pl-PL", "PLN"),
            ["de"] = ("de-DE", "EUR"),
            ["de-DE"] = ("de-DE", "EUR"),
            ["de-AT"] = ("de-AT", "EUR"),
            ["de-CH"] = ("de-CH", "CHF"),
            ["fr"] = ("fr-FR", "EUR"),
            ["fr-FR"] = ("fr-FR", "EUR"),
            ["fr-BE"] = ("fr-BE", "EUR"),
            ["fr-CH"] = ("fr-CH", "CHF"),
            ["en"] = (DefaultLocale, "USD"),
            [DefaultLocale] = (DefaultLocale, "USD"),
            ["en-GB"] = ("en-GB", "GBP"),
            ["en-AU"] = ("en-AU", "AUD"),
            ["es"] = ("es-ES", "EUR"),
            ["es-ES"] = ("es-ES", "EUR"),
            ["it"] = ("it-IT", "EUR"),
            ["it-IT"] = ("it-IT", "EUR"),
            ["nl"] = ("nl-NL", "EUR"),
            ["nl-NL"] = ("nl-NL", "EUR"),
            ["pt"] = ("pt-PT", "EUR"),
            ["pt-PT"] = ("pt-PT", "EUR"),
            ["pt-BR"] = ("pt-BR", "BRL"),
        };

    private const string DefaultLocale = "en-US";
    private const string DefaultCurrency = "USD";
    private const string DefaultTimezone = "Etc/UTC";

    private const string OnboardingCompletedEvent = "user.onboarding.completed";
    private const string DemoContentRequestedEvent = "home.demo-content.requested";

    public async Task<OnboardingStatusResponse> GetStatusAsync(
        Guid userId,
        string? acceptLanguage,
        string? acceptTimezone,
        CancellationToken cancellationToken = default)
    {
        var user = await dbContext.Users
            .AsNoTracking()
            .SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);

        var homeAlreadyConfigured = await dbContext.Users
            .AsNoTracking()
            .AnyAsync(u => u.Id != userId && u.OnboardingCompletedAtUtc != null, cancellationToken);

        var shouldShow = user?.OnboardingCompletedAtUtc is null && !homeAlreadyConfigured;

        if (user is not null && user.OnboardingCompletedAtUtc is null && homeAlreadyConfigured)
        {
            await MarkOnboardingSkippedForJoiningMemberAsync(userId, cancellationToken);
        }

        var (locale, currency, timezone) = ResolveSuggestions(acceptLanguage, acceptTimezone);

        return new OnboardingStatusResponse(shouldShow, timezone, locale, currency, homeAlreadyConfigured);
    }

    private async Task MarkOnboardingSkippedForJoiningMemberAsync(Guid userId, CancellationToken cancellationToken)
    {
        var tracked = await dbContext.Users.SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (tracked is null || tracked.OnboardingCompletedAtUtc is not null)
        {
            return;
        }

        tracked.MarkOnboardingCompleted(systemClock.UtcNow);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException race) when (DatabaseContention.IsLostOptimisticRace(race))
        {
            dbContext.ChangeTracker.Clear();
            LogSkipStampNotPersisted(logger, userId);
        }
    }

    public async Task<CompleteOnboardingResponse> CompleteAsync(Guid userId, CompleteOnboardingRequest request, CancellationToken cancellationToken = default)
    {
        var now = systemClock.UtcNow;

        var user = await dbContext.Users
            .SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);

        if (user is null)
        {
            logger.LogWarning("Onboarding complete called for unknown user {UserId}.", userId);
            return new CompleteOnboardingResponse(request.ChoseDemo, "skipped");
        }

        if (user.OnboardingCompletedAtUtc is not null)
        {
            throw new OnboardingAlreadyCompletedException();
        }

        var isFirstOnboarding = !await dbContext.Users
            .AsNoTracking()
            .AnyAsync(u => u.Id != userId && u.OnboardingCompletedAtUtc != null, cancellationToken);

        var (home, homeChanged) = await ResolveHomeAsync(userId, request, isFirstOnboarding, now, cancellationToken);

        async Task SaveAsync()
        {
            if (!homeChanged)
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                return;
            }

            await changeWriter.WriteAsync([new ChangeEntry(HomeReconciler.Type)], () => dbContext.SaveChangesAsync(cancellationToken), cancellationToken);
            homeChanged = false;
        }

        await EnsureFirstRoomAsync(request, home, now, SaveAsync, cancellationToken);

        var demoStatus = "skipped";
        DemoContentSeedStatusResponse? demoSeed = null;
        if (request.ChoseDemo)
        {
            await SaveAsync();

            var target = new Reeve.Infrastructure.Persistence.SeedData.DemoContent.DemoContentTarget(
                HomeId: home.Id,
                OwnerUserId: userId,
                WorkflowOwnerUserId: userId,
                ManageFavorites: true);
            demoSeed = await demoContentRuns.StartAsync(OnboardingRunId(userId), target, cancellationToken);
            demoStatus = "queued";
        }

        user.MarkOnboardingCompleted(now);

        await SaveAsync();

        await auditWriter.WriteAsync(new AppAuditEntry(
            ActorUserId: userId,
            Action: OnboardingCompletedEvent,
            EntityType: "User",
            EntityId: userId,
            Metadata: new { choseDemo = request.ChoseDemo, demoStatus, demoRunId = demoSeed?.RunId }), cancellationToken);

        return new CompleteOnboardingResponse(request.ChoseDemo, demoStatus, demoSeed);
    }

    private async Task<(Home Home, bool HomeChanged)> ResolveHomeAsync(
        Guid userId, CompleteOnboardingRequest request, bool isFirstOnboarding, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var homeChanged = false;
        var managedHome = homeConfig.IsManaged ? homeConfig.TryGet() : null;
        var home = await dbContext.Homes.OrderBy(entity => entity.CreatedAtUtc).ThenBy(entity => entity.Id).FirstOrDefaultAsync(cancellationToken);
        if (managedHome is not null)
        {
            if (home is null)
            {
                home = new Home(SeedIds.HomeId, managedHome.Name, now);
                dbContext.Homes.Add(home);
            }

            LogHomeSettingsManaged(logger, userId);
        }
        else if (home is null)
        {
            var homeName = string.IsNullOrWhiteSpace(request.HomeName) ? "My Home" : request.HomeName;
            home = new Home(SeedIds.HomeId, homeName, now);
            homeChanged = true;
            dbContext.Homes.Add(home);

            home.SetTimeZone(request.Timezone);
            home.SetLocaleAndCurrency(request.Locale, request.Currency);
        }
        else if (isFirstOnboarding)
        {
            homeChanged = true;
            if (!string.IsNullOrWhiteSpace(request.HomeName))
            {
                home.Rename(request.HomeName);
            }

            home.SetTimeZone(request.Timezone);
            home.SetLocaleAndCurrency(request.Locale, request.Currency);
        }
        else
        {
            LogHomeAlreadyConfigured(logger, userId);
        }

        return (home, homeChanged);
    }

    private async Task EnsureFirstRoomAsync(
        CompleteOnboardingRequest request, Home home, DateTimeOffset now, Func<Task> saveAsync, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.FirstRoomName))
        {
            var normalizedRoomName = request.FirstRoomName.Trim();
            var roomExists = await dbContext.Rooms.NamedLike(home.Id, normalizedRoomName).AnyAsync(cancellationToken);

            if (!roomExists)
            {
                var room = new Room(Guid.NewGuid(), home.Id, normalizedRoomName, 0, null, now);
                dbContext.Rooms.Add(room);
                try
                {
                    await saveAsync();
                }
                catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_rooms_HomeId_Name" })
                {
                    dbContext.Entry(room).State = EntityState.Detached;
                }
            }
        }
    }

    public async Task SkipAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var now = systemClock.UtcNow;

        var user = await dbContext.Users
            .SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);

        if (user is null)
        {
            logger.LogWarning("Onboarding skip called for unknown user {UserId}.", userId);
            return;
        }

        user.MarkOnboardingCompleted(now);
        await dbContext.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new AppAuditEntry(
            ActorUserId: userId,
            Action: "user.onboarding.skipped",
            EntityType: "User",
            EntityId: userId), cancellationToken);
    }

    public async Task<DemoContentSeedStatusResponse> SeedDemoContentAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var home = await dbContext.Homes.OrderBy(entity => entity.CreatedAtUtc).ThenBy(entity => entity.Id).FirstOrDefaultAsync(cancellationToken);
        if (home is null)
        {
            logger.LogWarning("Demo-content seed requested by user {UserId} but no home is configured.", userId);
            return new DemoContentSeedStatusResponse(
                RunId: null,
                State: DemoContentSeedStates.Failed,
                Outcome: "noHome",
                Detail: "No home is configured yet, so there is nothing to add demo content to. Finish the home setup first.");
        }

        var target = new Reeve.Infrastructure.Persistence.SeedData.DemoContent.DemoContentTarget(
            HomeId: home.Id,
            OwnerUserId: userId,
            WorkflowOwnerUserId: userId,
            ManageFavorites: true);
        var status = await demoContentRuns.StartAsync($"reseed-{Guid.NewGuid():N}", target, cancellationToken);

        await auditWriter.WriteAsync(new AppAuditEntry(
            ActorUserId: userId,
            Action: DemoContentRequestedEvent,
            EntityType: "Home",
            EntityId: home.Id,
            Metadata: new { runId = status.RunId }), cancellationToken);

        return status;
    }

    public async Task<DemoContentSeedStatusResponse> GetLatestDemoContentRunAsync(CancellationToken cancellationToken = default)
    {
        var since = systemClock.UtcNow - demoContentRuns.Retention;
        var metadata = await dbContext.AuditEntries.AsNoTracking()
            .Where(entry => entry.CreatedAtUtc >= since)
            .Where(entry => entry.EventType == DemoContentRequestedEvent
                || (entry.EventType == OnboardingCompletedEvent
                    && EF.Functions.JsonContains(entry.MetadataJson!, ChoseDemoMetadata)))
            .OrderByDescending(entry => entry.CreatedAtUtc)
            .ThenByDescending(entry => entry.Id)
            .Select(entry => entry.MetadataJson)
            .FirstOrDefaultAsync(cancellationToken);

        var runId = ReadStartedRunId(metadata);
        return runId is null
            ? new DemoContentSeedStatusResponse(null, DemoContentSeedStates.None)
            : await demoContentRuns.GetAsync(runId, cancellationToken);
    }

    public Task<DemoContentPreflightResponse> GetDemoContentPreflightAsync(CancellationToken cancellationToken = default) =>
        demoContentPreflight.CheckAsync(cancellationToken);

    private static readonly string ChoseDemoMetadata = JsonSerializer.Serialize(new { choseDemo = true });

    private static string? ReadStartedRunId(string? metadataJson)
    {
        if (metadataJson is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(metadataJson);
        foreach (var name in new[] { "runId", "demoRunId" })
        {
            if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }

        return null;
    }

    private static string OnboardingRunId(Guid userId) => $"onboarding-{userId:N}";

    private static (string Locale, string Currency, string Timezone) ResolveSuggestions(
        string? acceptLanguage,
        string? acceptTimezone)
    {
        var timezone = !string.IsNullOrWhiteSpace(acceptTimezone) ? acceptTimezone : DefaultTimezone;

        if (!string.IsNullOrWhiteSpace(acceptLanguage))
        {
            var tags = acceptLanguage
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(tag => tag.Split(';')[0].Trim())
                .Where(tag => !string.IsNullOrEmpty(tag));

            foreach (var tag in tags)
            {
                if (LocaleSuggestions.TryGetValue(tag, out var match))
                {
                    return (match.Locale, match.Currency, timezone);
                }

                var primaryTag = tag.Split('-')[0];
                if (LocaleSuggestions.TryGetValue(primaryTag, out var primaryMatch))
                {
                    return (primaryMatch.Locale, primaryMatch.Currency, timezone);
                }
            }
        }

        return (DefaultLocale, DefaultCurrency, timezone);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Onboarding skip stamp for user {UserId} was not persisted; the account no longer exists.")]
    private static partial void LogSkipStampNotPersisted(ILogger logger, Guid userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Onboarding for user {UserId} did not modify Home settings because the deployment manages them.")]
    private static partial void LogHomeSettingsManaged(ILogger logger, Guid userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Onboarding for user {UserId} did not modify Home settings (name/timezone) because the home was already configured by an earlier onboarding.")]
    private static partial void LogHomeAlreadyConfigured(ILogger logger, Guid userId);
}
