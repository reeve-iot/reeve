using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Application.Auditing;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using Reeve.Application.Configuration;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Helpers;

public static class HelperEventConstants
{
    public const string SourceType = "helper";
    public const string SourceIdPrefix = "helper:";

    public static string BuildSourceId(Guid helperId) => SourceIdPrefix + helperId.ToString("D");
}

public sealed partial class HelperService : IHelperService, IAsyncDisposable
{
    private static readonly Regex HelperNameRegex = HelperNameValidationRegex();

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex HelperNameValidationRegex();

    private readonly IServiceScopeFactory scopeFactory;
    private readonly InfrastructureDeviceStateFeed stateFeed;
    private readonly ISystemClock clock;
    private readonly IOptions<HelpersOptions> options;
    private readonly ILogger<HelperService> logger;
    private readonly HelperCoalescer _coalescer;
    private readonly IExpressionDependencyWalker _dependencyWalker;
    private readonly IHelperEvaluationQueue _evaluationQueue;
    private readonly HelperTypedTreeCache _treeCache;
    private readonly IFeatureConfig<HomeConfig> _homeConfig;

    public HelperService(
        IServiceScopeFactory scopeFactory,
        InfrastructureDeviceStateFeed stateFeed,
        ISystemClock clock,
        IOptions<HelpersOptions> options,
        ILogger<HelperService> logger,
        ILogger<HelperCoalescer> coalescerLogger,
        IExpressionDependencyWalker dependencyWalker,
        IHelperEvaluationQueue evaluationQueue,
        HelperTypedTreeCache treeCache,
        IFeatureConfig<HomeConfig> homeConfig)
    {
        this.scopeFactory = scopeFactory;
        this.stateFeed = stateFeed;
        this.clock = clock;
        this.options = options;
        this.logger = logger;
        _dependencyWalker = dependencyWalker;
        _evaluationQueue = evaluationQueue;
        _treeCache = treeCache;
        _homeConfig = homeConfig;
        _coalescer = new HelperCoalescer((id, delta, ct) => FlushCounterAsync(id, delta, ct), coalescerLogger);
    }

    internal Task FlushCoalescerAsync(CancellationToken cancellationToken = default)
        => _coalescer.FlushAllAsync(cancellationToken);

    public async Task<HelperDto> CreateAsync(HelperCreateInput input, CancellationToken cancellationToken)
    {
        ValidateName(input.Name);

        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var count = await dbContext.Helpers.CountAsync(cancellationToken).ConfigureAwait(false);
        if (count >= options.Value.MaxHelpers)
            throw new HelperLimitReachedDomainException(
                $"Helper limit reached ({options.Value.MaxHelpers}).");

        var deviceFriendlyName = await ResolveAttachedDeviceFriendlyNameAsync(dbContext, input, cancellationToken).ConfigureAwait(false);

        var duplicate = await dbContext.Helpers.AnyAsync(
            h => h.Name == input.Name && h.AttachedToLogicalDeviceId == input.AttachedToLogicalDeviceId,
            cancellationToken).ConfigureAwait(false);
        if (duplicate)
            throw new HelperDuplicateNameDomainException(
                $"Helper named '{input.Name}' already exists in this scope.");

        var declaredResult = DeclaredResultOfCreate(input);
        var validatedConfig = ValidateAndCanonicaliseConfig(input.Type, input.ConfigJson);
        var validatedValue = input.Type == HelperType.ExpressionDerived
            ? (string.IsNullOrWhiteSpace(input.ValueJson) ? "null" : input.ValueJson)
            : ValidateAndCoerceValue(input.Type, input.ValueJson, validatedConfig);
        var now = clock.UtcNow;

        var entityId = input.Id == Guid.Empty ? Guid.NewGuid() : input.Id;
        IReadOnlySet<string> deps = new HashSet<string>();
        if (input.Type == HelperType.ExpressionDerived)
        {
            if (string.IsNullOrWhiteSpace(input.ExpressionBody))
                throw new HelperInvalidValueDomainException(
                    "ExpressionDerived helpers require a non-empty expression body.");

            EnsureExpressionParses(input.ExpressionBody);
            deps = _dependencyWalker.DependenciesFromSource(input.ExpressionBody);
            await EnsureResultTermAsync(scope, dbContext, input.ExpressionBody, declaredResult!, deps, cancellationToken)
                .ConfigureAwait(false);
        }

        var entity = new Helper(
            entityId,
            input.Type,
            input.Name,
            input.DisplayName,
            validatedValue,
            validatedConfig,
            input.AttachedToLogicalDeviceId,
            input.CreatedByUserId,
            now,
            declaredResult?.ToString());

        if (input.Type == HelperType.ExpressionDerived)
        {
            entity.SetExpression(input.ExpressionBody, input.EvaluationDebounceMs, now);

            await SerialiseDependencyWriteAsync(
                dbContext,
                entity.Id,
                deps,
                HelperDependencyGraph.NodeKey(input.Name, deviceFriendlyName),
                () =>
                {
                    dbContext.Helpers.Add(entity);
                    AddDependencyRows(dbContext, entity.Id, deps, now);
                    return dbContext.SaveChangesAsync(cancellationToken);
                },
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            dbContext.Helpers.Add(entity);
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (input.Type == HelperType.ExpressionDerived)
            await PublishDependencyRegistrationAsync(entity.Id, input.CreatedByUserId, deps, cancellationToken).ConfigureAwait(false);

        return ToDto(entity, deps.Count > 0 ? deps.ToList() : null);
    }

    private static async Task<string?> ResolveAttachedDeviceFriendlyNameAsync(
        ReeveDbContext dbContext, HelperCreateInput input, CancellationToken cancellationToken)
    {
        string? deviceFriendlyName = null;
        if (input.AttachedToLogicalDeviceId.HasValue)
        {
            var deviceId = input.AttachedToLogicalDeviceId.Value;
            deviceFriendlyName = await dbContext.LogicalDevices
                .Where(d => d.Id == deviceId)
                .Select(d => d.FriendlyName)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (deviceFriendlyName is null)
                throw new HelperInvalidValueDomainException(
                    $"Logical device '{deviceId}' not found for helper attachment.");
        }

        return deviceFriendlyName;
    }

    private async Task PublishDependencyRegistrationAsync(
        Guid entityId, Guid? actorUserId, IReadOnlySet<string> dependencies, CancellationToken cancellationToken)
    {
        _evaluationQueue.Enqueue(new HelperEvaluationRequest(entityId, HelperTriggerSource.User, clock.UtcNow));

        using var auditScope = scopeFactory.CreateScope();
        var auditWriter = auditScope.ServiceProvider.GetService<IAuditWriter>();
        if (auditWriter != null)
        {
            await auditWriter.WriteAsync(new ApplicationAuditEntry(
                ActorUserId: actorUserId,
                Action: "helper.dependency.registered",
                EntityType: "Helper",
                EntityId: entityId,
                Metadata: new { dependencies = dependencies.ToArray() }),
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<HelperDto> UpdateAsync(Guid id, HelperUpdateInput input, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var entity = await dbContext.Helpers
            .SingleOrDefaultAsync(h => h.Id == id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new HelperNotFoundDomainException($"Helper '{id}' not found.");

        var declaring = input.ResultType is not null && entity.ResultType is null;
        var retyping = input.ResultType is not null && entity.ResultType is not null && input.ResultType != entity.ResultType;
        RefuseInvalidResultTypeChange(entity, input, declaring || retyping);

        var newValueType = PlanValueTypeChange(entity, input);
        var validatedConfig = ValidateAndCanonicaliseConfig(newValueType ?? entity.Type, input.ConfigJson);
        var validatedValue = newValueType is { } graded ? ValidateAndCoerceValue(graded, input.ValueJson!, validatedConfig) : null;
        var previousValue = entity.ValueJson;
        var now = clock.UtcNow;
        entity.UpdateMetadata(input.DisplayName, validatedConfig, now);

        var oldTerm = HelperTerms.Of(entity);
        var newTerm = NewTermOf(newValueType, retyping, input);
        var termChanges = newTerm != oldTerm;
        using var proposal = newTerm is not null ? HelperResolver.Propose(entity.Id, newTerm) : null;

        IReadOnlySet<string>? newDeps = null;
        var bodyChanged = input.ExpressionBody != null && input.ExpressionBody.Trim() != entity.ExpressionBody;
        if (entity.Type == HelperType.ExpressionDerived && (bodyChanged || declaring || retyping))
        {
            newDeps = await UpdateExpressionAsync(
                scope, dbContext, entity, input, bodyChanged, declaring, retyping, proposal, termChanges, now, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await UpdateValueAsync(
                scope, dbContext, entity, input, newValueType, validatedValue, previousValue, proposal, termChanges, now, cancellationToken)
                .ConfigureAwait(false);
        }

        if (retyping && entity.ValueJson != previousValue)
            await EmitChangeAsync(entity, previousValue, entity.ValueJson, cancellationToken).ConfigureAwait(false);

        if (newDeps != null)
            await PublishDependencyRegistrationAsync(entity.Id, null, newDeps, cancellationToken).ConfigureAwait(false);

        var depsForDto = newDeps?.ToList()
            ?? await dbContext.HelperExpressionDependencies
                .AsNoTracking()
                .Where(d => d.HelperId == id)
                .Select(d => d.DependencyKey)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

        return ToDto(entity, depsForDto.Count > 0 ? depsForDto : null);
    }

    private static void RefuseInvalidResultTypeChange(Helper entity, HelperUpdateInput input, bool changesResultType)
    {
        if (changesResultType && (entity.Type != HelperType.ExpressionDerived
                || !HelperResultTypes.TryParse(input.ResultType, out _)))
            throw new HelperInvalidValueDomainException(
                "Only an expression-derived helper has a result type, and it must be a valid one.");
    }

    private static string? NewTermOf(HelperType? newValueType, bool retyping, HelperUpdateInput input) =>
        newValueType is { } changed ? HelperTerms.Of(changed) : retyping ? input.ResultType : null;

    private async Task<IReadOnlySet<string>> UpdateExpressionAsync(
        IServiceScope scope,
        ReeveDbContext dbContext,
        Helper entity,
        HelperUpdateInput input,
        bool bodyChanged,
        bool declaring,
        bool retyping,
        HelperTermProposal? proposal,
        bool termChanges,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var id = entity.Id;
        var body = bodyChanged ? input.ExpressionBody! : entity.ExpressionBody;
        if (string.IsNullOrWhiteSpace(body))
            throw new HelperInvalidValueDomainException(
                "A result type is declared against an expression body, and this helper has none; send the body with it.");
        EnsureExpressionParses(body);
        var newDeps = _dependencyWalker.DependenciesFromSource(body);
        PortTerm? declared;
        if (!(declaring || retyping
                ? HelperResultTypes.TryParse(input.ResultType, out declared)
                : HelperResultTypes.TryParse(entity.ResultType, out declared)))
            throw new HelperInvalidValueDomainException(
                "The helper has no result type, so its expression cannot be checked; declare one with the new expression.");
        try
        {
            await EnsureResultTermAsync(scope, dbContext, body, declared, newDeps, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HelperInvalidValueDomainException ex) when (retyping)
        {
            throw new HelperInvalidValueDomainException($"The result type cannot change to {declared}: {ex.Message}");
        }

        if (declaring)
            entity.DeclareResultType(declared.ToString(), now);
        if (retyping)
        {
            await RefuseUnlessDependentsAcceptAsync(scope, dbContext, entity, proposal!, termChanges, cancellationToken).ConfigureAwait(false);
            entity.ReplaceResultType(declared.ToString(), now);
        }

        entity.SetExpression(body, input.EvaluationDebounceMs ?? entity.EvaluationDebounceMs, now);

        await SerialiseDependencyWriteAsync(
            dbContext,
            entity.Id,
            newDeps,
            null,
            async () =>
            {
                var existingDeps = await dbContext.HelperExpressionDependencies
                    .Where(d => d.HelperId == id)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                dbContext.HelperExpressionDependencies.RemoveRange(existingDeps);
                AddDependencyRows(dbContext, entity.Id, newDeps, now);
                await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return newDeps;
    }

    private async Task UpdateValueAsync(
        IServiceScope scope,
        ReeveDbContext dbContext,
        Helper entity,
        HelperUpdateInput input,
        HelperType? newValueType,
        string? validatedValue,
        string previousValue,
        HelperTermProposal? proposal,
        bool termChanges,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (entity.Type == HelperType.ExpressionDerived && input.EvaluationDebounceMs is { } debounce)
            entity.SetExpression(entity.ExpressionBody, debounce, now);
        if (newValueType is { } toType)
        {
            await RefuseUnlessDependentsAcceptAsync(scope, dbContext, entity, proposal!, termChanges, cancellationToken).ConfigureAwait(false);
            entity.ChangeValueType(toType, validatedValue!, now);
        }

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (newValueType is not null && entity.ValueJson != previousValue)
            await EmitChangeAsync(entity, previousValue, entity.ValueJson, cancellationToken).ConfigureAwait(false);
    }

    private static HelperType? PlanValueTypeChange(Helper entity, HelperUpdateInput input)
    {
        if (input.Type is not { } requested || requested == entity.Type)
        {
            if (input.ValueJson is not null)
                throw new HelperInvalidValueDomainException("A value is carried only by a type change; write the value through the value endpoint.");
            return null;
        }

        if (!Enum.IsDefined(requested) || !Helper.IsValueType(requested) || !Helper.IsValueType(entity.Type))
            throw new HelperInvalidValueDomainException(
                "Only a Boolean, Number, Counter or DateTime helper changes type, and only to another of these.");
        if (string.IsNullOrWhiteSpace(input.ValueJson))
            throw new HelperInvalidValueDomainException("A type change carries the new value: send valueJson.");
        return requested;
    }

    private async Task RefuseUnlessDependentsAcceptAsync(
        IServiceScope scope, ReeveDbContext dbContext, Helper entity, HelperTermProposal proposal, bool termChanges,
        CancellationToken cancellationToken)
    {
        var found = await HelperTypeChangeCheck.GatherAsync(scope.ServiceProvider, entity.Id, proposal, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<ReadingHelperFacts> readers = termChanges
            ? await RetypeReadersAsync(scope, dbContext, entity, cancellationToken).ConfigureAwait(false)
            : [];
        proposal.Dispose();
        var blockers = HelperTypeChangeDecision.Decide(found.Versions, readers, termChanges, found.UnreadableRows, found.Triggers);
        if (blockers.Count > 0)
            throw new HelperTypeChangeRefusedDomainException(
                $"Helper '{entity.Name}' cannot change type while {blockers.Count} thing(s) depend on the old one.", blockers);
    }

    private async Task<IReadOnlyList<ReadingHelperFacts>> RetypeReadersAsync(
        IServiceScope scope, ReeveDbContext dbContext, Helper changed, CancellationToken cancellationToken)
    {
        var graph = await HelperDependencyGraph.ReadAsync(dbContext, cancellationToken).ConfigureAwait(false);
        var readerIds = graph.ReadersOf(changed.Id);
        var readers = await dbContext.Helpers.AsNoTracking()
            .Where(h => readerIds.Contains(h.Id) && h.Type == HelperType.ExpressionDerived)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var facts = new List<ReadingHelperFacts>();
        foreach (var reader in readers)
        {
            if (string.IsNullOrWhiteSpace(reader.ExpressionBody) || !HelperResultTypes.TryParse(reader.ResultType, out var declared))
            {
                facts.Add(new ReadingHelperFacts(reader.Name, null, Untyped: true));
                continue;
            }

            string? refusal = null;
            try
            {
                await EnsureResultTermAsync(
                    scope, dbContext, reader.ExpressionBody, declared,
                    _dependencyWalker.DependenciesFromSource(reader.ExpressionBody), cancellationToken).ConfigureAwait(false);
            }
            catch (HelperInvalidValueDomainException ex)
            {
                refusal = ex.Message;
            }

            facts.Add(new ReadingHelperFacts(reader.Name, refusal));
        }

        return facts;
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var entity = await dbContext.Helpers
            .SingleOrDefaultAsync(h => h.Id == id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new HelperNotFoundDomainException($"Helper '{id}' not found.");

        dbContext.Helpers.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _treeCache.Remove(id);
    }

    public async Task<HelperDto?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var entity = await dbContext.Helpers
            .AsNoTracking()
            .SingleOrDefaultAsync(h => h.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (entity == null) return null;

        List<string>? deps = null;
        if (entity.Type == HelperType.ExpressionDerived)
        {
            deps = await dbContext.HelperExpressionDependencies
                .AsNoTracking()
                .Where(d => d.HelperId == id)
                .Select(d => d.DependencyKey)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        return ToDto(entity, deps);
    }

    public async Task<IReadOnlyCollection<HelperDto>> ListAsync(Guid? attachedToLogicalDeviceId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        IQueryable<Helper> query = dbContext.Helpers.AsNoTracking();
        if (attachedToLogicalDeviceId.HasValue)
        {
            var deviceId = attachedToLogicalDeviceId.Value;
            query = query.Where(h => h.AttachedToLogicalDeviceId == deviceId);
        }
        var rows = await query.OrderBy(h => h.Name).ToListAsync(cancellationToken).ConfigureAwait(false);

        var expressionHelperIds = rows
            .Where(h => h.Type == HelperType.ExpressionDerived)
            .Select(h => h.Id)
            .ToHashSet();

        Dictionary<Guid, List<string>> depsByHelper = new();
        if (expressionHelperIds.Count > 0)
        {
            var allDeps = await dbContext.HelperExpressionDependencies
                .AsNoTracking()
                .Where(d => expressionHelperIds.Contains(d.HelperId))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var dep in allDeps)
            {
                if (!depsByHelper.TryGetValue(dep.HelperId, out var list))
                {
                    list = new List<string>();
                    depsByHelper[dep.HelperId] = list;
                }
                list.Add(dep.DependencyKey);
            }
        }

        return rows.Select(h =>
        {
            depsByHelper.TryGetValue(h.Id, out var deps);
            return ToDto(h, deps);
        }).ToArray();
    }

    public async Task<HelperDto> SetValueAsync(Guid id, string valueJson, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var entity = await dbContext.Helpers
            .SingleOrDefaultAsync(h => h.Id == id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new HelperNotFoundDomainException($"Helper '{id}' not found.");

        var previousValue = entity.ValueJson;
        var gradedType = entity.Type;
        var validatedValue = ValidateAndCoerceValue(gradedType, valueJson, entity.ConfigJson);
        var now = clock.UtcNow;
        entity.SetValue(validatedValue, now);
        if (HelperDependencyGraph.IsRelational(dbContext))
        {
            var written = await dbContext.Helpers.Where(h => h.Id == id && h.Type == gradedType)
                .ExecuteUpdateAsync(set => set.SetProperty(h => h.ValueJson, validatedValue).SetProperty(h => h.UpdatedAtUtc, now), cancellationToken)
                .ConfigureAwait(false);
            if (written == 0)
                throw await dbContext.Helpers.AsNoTracking().AnyAsync(h => h.Id == id, cancellationToken).ConfigureAwait(false)
                    ? new HelperInvalidValueDomainException($"Helper '{entity.Name}' changed type while the value was being written; send it again.")
                    : new HelperNotFoundDomainException($"Helper '{id}' not found.");
        }
        else
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await EmitChangeAsync(entity, previousValue, validatedValue, cancellationToken).ConfigureAwait(false);

        return ToDto(entity);
    }

    public async Task<HelperDto> IncrementAsync(Guid id, long delta, CancellationToken cancellationToken)
    {
        using (var scope = scopeFactory.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var probe = await dbContext.Helpers
                .AsNoTracking()
                .SingleOrDefaultAsync(h => h.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new HelperNotFoundDomainException($"Helper '{id}' not found.");
            if (probe.Type != HelperType.Counter)
                throw new HelperNotACounterDomainException(
                    $"Helper '{probe.Name}' is not a counter (type={probe.Type}).");
        }

        await _coalescer.EnqueueAsync(id, delta, cancellationToken).ConfigureAwait(false);

        var current = await GetAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new HelperNotFoundDomainException($"Helper '{id}' not found.");
        return current;
    }

    private async Task FlushCounterAsync(Guid helperId, long delta, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            if (HelperDependencyGraph.IsRelational(dbContext))
            {
                await FlushCounterRelationalAsync(dbContext, helperId, delta, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await FlushCounterInMemoryAsync(dbContext, helperId, delta, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to flush coalesced counter increment for helper {HelperId}.", helperId);
        }
    }

    private static async Task<IDbContextTransaction?> BeginDependencyWriteTransactionAsync(
        ReeveDbContext dbContext, CancellationToken cancellationToken)
    {
        if (!HelperDependencyGraph.IsRelational(dbContext))
            return null;

        return await dbContext.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task SerialiseDependencyWriteAsync(
        ReeveDbContext dbContext,
        Guid helperId,
        IReadOnlySet<string> deps,
        string? newNodeKey,
        Func<Task> mutate,
        CancellationToken cancellationToken)
    {
        await using var tx = await BeginDependencyWriteTransactionAsync(dbContext, cancellationToken).ConfigureAwait(false);

        var graph = await HelperDependencyGraph.LockAndReadAsync(dbContext, cancellationToken).ConfigureAwait(false);
        graph.Check(helperId, deps, newNodeKey);

        await mutate().ConfigureAwait(false);
        if (tx != null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddDependencyRows(
        ReeveDbContext dbContext, Guid helperId, IReadOnlySet<string> deps, DateTimeOffset now)
    {
        foreach (var depKey in deps)
        {
            dbContext.HelperExpressionDependencies.Add(
                new HelperExpressionDependency(Guid.NewGuid(), helperId, depKey, now));
        }
    }

    private async Task FlushCounterRelationalAsync(
        ReeveDbContext dbContext,
        Guid helperId,
        long delta,
        CancellationToken cancellationToken)
    {
        await using var tx = await dbContext.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        await dbContext.Database
            .AdvisoryXactLockAsync(AdvisoryLockKey.FromHashedText(helperId.ToString("N")), cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var entity = await dbContext.Helpers
            .SingleOrDefaultAsync(h => h.Id == helperId, cancellationToken)
            .ConfigureAwait(false);
        if (entity == null)
        {
            logger.LogWarning("Coalesced flush dropped: helper {HelperId} no longer exists.", helperId);
            return;
        }

        if (entity.Type != HelperType.Counter)
        {
            logger.LogWarning("Coalesced flush dropped: helper {HelperId} is no longer a counter.", helperId);
            return;
        }

        var previousValue = entity.ValueJson;
        var currentRaw = ParseCounterValue(entity.ValueJson);
        var config = ParseCounterConfig(entity.ConfigJson);
        var newRaw = ApplyCounterDelta(currentRaw, delta, config);
        var newValue = newRaw.ToString(CultureInfo.InvariantCulture);

        var now = clock.UtcNow;
        var written = await dbContext.Helpers.Where(h => h.Id == helperId && h.Type == HelperType.Counter)
            .ExecuteUpdateAsync(set => set.SetProperty(h => h.ValueJson, newValue).SetProperty(h => h.UpdatedAtUtc, now), cancellationToken)
            .ConfigureAwait(false);
        if (written == 0)
        {
            logger.LogWarning("Coalesced flush dropped: helper {HelperId} is no longer a counter.", helperId);
            return;
        }

        entity.SetValue(newValue, now);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        if (previousValue != newValue)
        {
            await EmitChangeAsync(entity, previousValue, newValue, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task FlushCounterInMemoryAsync(
        ReeveDbContext dbContext,
        Guid helperId,
        long delta,
        CancellationToken cancellationToken)
    {
        var entity = await dbContext.Helpers
            .SingleOrDefaultAsync(h => h.Id == helperId, cancellationToken)
            .ConfigureAwait(false);
        if (entity == null)
        {
            logger.LogWarning("Coalesced flush dropped: helper {HelperId} no longer exists.", helperId);
            return;
        }

        if (entity.Type != HelperType.Counter)
        {
            logger.LogWarning("Coalesced flush dropped: helper {HelperId} is no longer a counter.", helperId);
            return;
        }

        var previousValue = entity.ValueJson;
        var currentRaw = ParseCounterValue(entity.ValueJson);
        var config = ParseCounterConfig(entity.ConfigJson);
        var newRaw = ApplyCounterDelta(currentRaw, delta, config);
        var newValue = newRaw.ToString(CultureInfo.InvariantCulture);

        entity.SetValue(newValue, clock.UtcNow);
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await EmitChangeAsync(entity, previousValue, newValue, cancellationToken).ConfigureAwait(false);
    }

    private Task EmitChangeAsync(Helper entity, string previousValue, string newValue, CancellationToken cancellationToken)
        => HelperEventState.EmitChangeAsync(
            stateFeed,
            entity.Id,
            entity.Name,
            entity.AttachedToLogicalDeviceId,
            previousValue,
            newValue,
            clock.UtcNow,
            cancellationToken);

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !HelperNameRegex.IsMatch(name))
            throw new HelperInvalidNameDomainException(
                "Helper name must match the pattern ^[a-z0-9_]{1,64}$.");
    }

    private static PortTerm? DeclaredResultOfCreate(HelperCreateInput input)
    {
        if (input.Type != HelperType.ExpressionDerived)
        {
            return input.ResultType is null
                ? null
                : throw new HelperInvalidValueDomainException("Only an expression-derived helper has a result type.");
        }

        return HelperResultTypes.TryParse(input.ResultType, out var declared)
            ? declared
            : throw new HelperInvalidValueDomainException(
                "ExpressionDerived helpers require a result type: a library scalar term (Boolean, Int, Number, String, DateTime), "
                + "nullable or not, or a Collection of one.");
    }

    public async Task<IReadOnlyCollection<Guid>> ReferencedDeviceIdsAsync(string expressionBody, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expressionBody))
            return [];

        IReadOnlySet<string> dependencies;
        try
        {
            dependencies = _dependencyWalker.DependenciesFromSource(expressionBody);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }

        var names = HelperDependencyKeys.DeviceNames(dependencies);
        foreach (var key in dependencies)
            if (HelperDependencyKeys.HelperDeviceNameOf(key) is { Length: > 0 } name)
                names.Add(name);
        if (names.Count == 0)
            return [];

        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await dbContext.LogicalDevices
            .AsNoTracking()
            .Where(d => names.Contains(d.FriendlyName) && d.RetiredAtUtc == null)
            .Select(d => d.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task EnsureResultTermAsync(
        IServiceScope scope,
        ReeveDbContext dbContext,
        string expressionBody,
        PortTerm declared,
        IReadOnlySet<string> dependencies,
        CancellationToken cancellationToken)
    {
        var expressionScope = await new HelperEvaluationContextBuilder(clock, _homeConfig)
            .BuildAsync(dbContext, scope.ServiceProvider.GetService<IHelperResolver>(), HelperDependencyKeys.DeviceNames(dependencies), expressionBody, cancellationToken)
            .ConfigureAwait(false);
        var typed = ExpressionTyper.Type(expressionBody, expressionScope.Typing);
        if (typed.Tree is null)
            throw new HelperInvalidValueDomainException(
                typed.Refusal is { } refusal ? $"{refusal.RuleId}: {refusal.Message}" : "The expression does not type.");
        if (!HelperResultTypes.Admits(declared, typed.Tree.Term))
            throw new HelperInvalidValueDomainException(HelperResultTypes.Mismatch(declared, typed.Tree.Term));
    }

    private static void EnsureExpressionParses(string expressionBody)
    {
        if (expressionBody is { Length: > ExpressionLimits.MaxExpressionLength })
            throw new HelperInvalidValueDomainException(
                $"Expression body exceeds the maximum length of {ExpressionLimits.MaxExpressionLength} characters.");
        try
        {
            ExpressionParser.Parse(expressionBody);
        }
        catch (ExpressionSyntaxException ex)
        {
            throw new HelperInvalidValueDomainException($"Expression body is not valid: {ex.Message}");
        }
    }

    private static string ValidateAndCanonicaliseConfig(HelperType type, string configJson)
    {
        var raw = string.IsNullOrWhiteSpace(configJson) ? "{}" : configJson;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new HelperInvalidValueDomainException("Helper config must be a JSON object.");

            switch (type)
            {
                case HelperType.Boolean:
                    break;
                case HelperType.Number:
                    EnsureNumericIfPresent(doc.RootElement, "min");
                    EnsureNumericIfPresent(doc.RootElement, "max");
                    EnsureNumericIfPresent(doc.RootElement, "step");
                    break;
                case HelperType.Counter:
                    EnsureIntIfPresent(doc.RootElement, "min");
                    EnsureIntIfPresent(doc.RootElement, "max");
                    EnsureIntIfPresent(doc.RootElement, "defaultIncrement");
                    EnsureBoolIfPresent(doc.RootElement, "wrapAround");
                    break;
                case HelperType.DateTime:
                    EnsureOneOfIfPresent(doc.RootElement, "precision", ["date", "minute", "second"]);
                    break;
                default:
                    break;
            }
            return raw;
        }
        catch (JsonException)
        {
            throw new HelperInvalidValueDomainException("Helper config is not valid JSON.");
        }
    }

    private static void EnsureNumericIfPresent(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var prop)) return;
        if (prop.ValueKind != JsonValueKind.Number)
            throw new HelperInvalidValueDomainException($"Config '{key}' must be numeric.");
    }

    private static void EnsureIntIfPresent(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var prop)) return;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out _))
            throw new HelperInvalidValueDomainException($"Config '{key}' must be an integer.");
    }

    private static void EnsureOneOfIfPresent(JsonElement obj, string key, IReadOnlyList<string> allowed)
    {
        if (!obj.TryGetProperty(key, out var prop)) return;
        if (prop.ValueKind != JsonValueKind.String || !allowed.Contains(prop.GetString(), StringComparer.Ordinal))
            throw new HelperInvalidValueDomainException(
                $"Config '{key}' must be one of: {string.Join(", ", allowed)}.");
    }

    private static void EnsureBoolIfPresent(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var prop)) return;
        if (prop.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
            throw new HelperInvalidValueDomainException($"Config '{key}' must be a boolean.");
    }

    internal static string ValidateAndCoerceValue(HelperType type, string valueJson, string configJson)
    {
        if (string.IsNullOrWhiteSpace(valueJson))
            throw new HelperInvalidValueDomainException("Helper value is required.");

        switch (type)
        {
            case HelperType.Boolean:
                return CoerceBooleanValue(valueJson);
            case HelperType.Number:
                return CoerceNumberValue(valueJson, configJson);
            case HelperType.Counter:
                return CoerceCounterValue(valueJson, configJson);
            case HelperType.DateTime:
                return CoerceInstantToEpochSeconds(valueJson);
            default:
                return valueJson;
        }
    }

    private static string CoerceBooleanValue(string valueJson)
    {
        using var doc = ParseJsonOrThrow(valueJson);
        if (doc.RootElement.ValueKind is JsonValueKind.True) return "true";
        if (doc.RootElement.ValueKind is JsonValueKind.False) return "false";
        throw new HelperInvalidValueDomainException("Boolean helper accepts only true or false (received " + valueJson + ").");
    }

    private static string CoerceNumberValue(string valueJson, string configJson)
    {
        using var doc = ParseJsonOrThrow(valueJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Number || !doc.RootElement.TryGetDouble(out var n))
            throw new HelperInvalidValueDomainException("Number helper requires a numeric value.");
        if (!double.IsFinite(n))
            throw new HelperInvalidValueDomainException("Number helper requires a finite numeric value.");
        var config = ParseNumberConfig(configJson);
        if (config.Min.HasValue && n < config.Min.Value)
            throw new HelperInvalidValueDomainException("value_out_of_range: value below min.");
        if (config.Max.HasValue && n > config.Max.Value)
            throw new HelperInvalidValueDomainException("value_out_of_range: value above max.");
        return n.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string CoerceCounterValue(string valueJson, string configJson)
    {
        using var doc = ParseJsonOrThrow(valueJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Number || !doc.RootElement.TryGetInt64(out var n))
            throw new HelperInvalidValueDomainException("Counter helper requires an integer value.");
        var config = ParseCounterConfig(configJson);
        if (config.Min.HasValue && n < config.Min.Value)
            throw new HelperInvalidValueDomainException("value_out_of_range: value below min.");
        if (config.Max.HasValue && n > config.Max.Value)
            throw new HelperInvalidValueDomainException("value_out_of_range: value above max.");
        return n.ToString(CultureInfo.InvariantCulture);
    }

    private static string CoerceInstantToEpochSeconds(string valueJson)
    {
        using var doc = ParseJsonOrThrow(valueJson);
        var root = doc.RootElement;

        long epochSeconds;
        switch (root.ValueKind)
        {
            case JsonValueKind.Number:
                if (!root.TryGetInt64(out epochSeconds))
                    throw new HelperInvalidValueDomainException(
                        "DateTime helper requires whole Unix seconds, not a fractional or out-of-range number.");
                break;

            case JsonValueKind.String:
                var text = root.GetString();
                if (!DateTimeOffset.TryParse(
                        text,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                        out var parsed))
                {
                    throw new HelperInvalidValueDomainException(
                        "DateTime helper requires Unix seconds or an ISO-8601 timestamp.");
                }
                epochSeconds = parsed.ToUnixTimeSeconds();
                break;

            default:
                throw new HelperInvalidValueDomainException(
                    "DateTime helper requires Unix seconds or an ISO-8601 timestamp.");
        }

        if (epochSeconds < MinInstantEpochSeconds || epochSeconds > MaxInstantEpochSeconds)
            throw new HelperInvalidValueDomainException(
                "value_out_of_range: DateTime helper must fall between 1970-01-01 and 9999-12-31 UTC.");

        return epochSeconds.ToString(CultureInfo.InvariantCulture);
    }

    private const long MinInstantEpochSeconds = 0;

    private const long MaxInstantEpochSeconds = 253402300799;

    private static JsonDocument ParseJsonOrThrow(string json)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException)
        {
            throw new HelperInvalidValueDomainException("Helper value is not valid JSON.");
        }
    }

    private static NumberConfig ParseNumberConfig(string configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson)) return default;
        using var doc = JsonDocument.Parse(configJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return default;
        double? min = root.TryGetProperty("min", out var minEl) && minEl.ValueKind == JsonValueKind.Number ? minEl.GetDouble() : null;
        double? max = root.TryGetProperty("max", out var maxEl) && maxEl.ValueKind == JsonValueKind.Number ? maxEl.GetDouble() : null;
        return new NumberConfig(min, max);
    }

    private static CounterConfig ParseCounterConfig(string configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson)) return default;
        using var doc = JsonDocument.Parse(configJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return default;
        long? min = root.TryGetProperty("min", out var minEl) && minEl.ValueKind == JsonValueKind.Number && minEl.TryGetInt64(out var mi) ? mi : null;
        long? max = root.TryGetProperty("max", out var maxEl) && maxEl.ValueKind == JsonValueKind.Number && maxEl.TryGetInt64(out var ma) ? ma : null;
        bool wrap = root.TryGetProperty("wrapAround", out var wrEl) && wrEl.ValueKind == JsonValueKind.True;
        return new CounterConfig(min, max, wrap);
    }

    private static long ParseCounterValue(string valueJson)
    {
        if (string.IsNullOrWhiteSpace(valueJson)) return 0;
        if (long.TryParse(valueJson, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n;
        try
        {
            using var doc = JsonDocument.Parse(valueJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Number && doc.RootElement.TryGetInt64(out var fromJson))
                return fromJson;
        }
        catch (JsonException) { }
        return 0;
    }

    private static long ApplyCounterDelta(long current, long delta, CounterConfig config)
    {
        var next = unchecked(current + delta);
        if (config.Min.HasValue || config.Max.HasValue)
        {
            var min = config.Min ?? long.MinValue;
            var max = config.Max ?? long.MaxValue;
            if (config.WrapAround)
            {
                if (max <= min) return current;
                var range = max - min + 1;
                var rel = ((next - min) % range + range) % range;
                next = min + rel;
            }
            else
            {
                if (next < min) next = min;
                if (next > max) next = max;
            }
        }
        return next;
    }

    private static HelperDto ToDto(Helper h, IReadOnlyList<string>? dependencies = null) => new(
        h.Id,
        h.Type.ToString(),
        h.Name,
        h.DisplayName,
        h.ValueJson,
        h.ConfigJson,
        h.AttachedToLogicalDeviceId,
        h.CreatedAtUtc,
        h.UpdatedAtUtc,
        ExpressionBody: h.ExpressionBody,
        EvaluationDebounceMs: h.EvaluationDebounceMs,
        Dependencies: dependencies,
        LastEvaluationStatus: h.LastEvaluationStatus.ToString(),
        LastEvaluationDetail: h.LastEvaluationDetail,
        LastEvaluationStatusChangedAtUtc: h.LastEvaluationStatusChangedAtUtc,
        ResultType: h.ResultType);

    public async ValueTask DisposeAsync()
    {
        await _coalescer.DisposeAsync().ConfigureAwait(false);
    }

    private readonly record struct NumberConfig(double? Min, double? Max);

    private readonly record struct CounterConfig(long? Min, long? Max, bool WrapAround);
}
