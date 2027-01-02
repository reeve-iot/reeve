using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Alerts.Following;
using System.Text.Json;
using System.Text.RegularExpressions;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

public static class HelperEventConstants
{
    public const string SourceType = "helper";
    public const string SourceIdPrefix = "helper:";

    public static string BuildSourceId(Guid helperId) => SourceIdPrefix + helperId.ToString("D");
}

public sealed partial class HelperService : IHelperService
{
    private static readonly Regex HelperNameRegex = HelperNameValidationRegex();

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex HelperNameValidationRegex();

    private readonly IServiceScopeFactory scopeFactory;
    private readonly InfrastructureDeviceStateFeed stateFeed;
    private readonly ISystemClock clock;
    private readonly IBusinessEvents events;
    private readonly IOptions<HelpersOptions> options;
    private readonly IExpressionDependencyWalker _dependencyWalker;
    private readonly IHelperEvaluationRequests _evaluationRequests;
    private readonly HelperTypedTreeCache _treeCache;
    private readonly HelperEvaluationContextBuilder _contextBuilder;
    private readonly ILiveHelperValues _values;
    private readonly IConfigView<DeviceState> _devices;
    private readonly IConfigView<HelperState> _helpers;

    public HelperService(
        IServiceScopeFactory scopeFactory,
        InfrastructureDeviceStateFeed stateFeed,
        ISystemClock clock,
        IOptions<HelpersOptions> options,
        IExpressionDependencyWalker dependencyWalker,
        IHelperEvaluationRequests evaluationRequests,
        HelperTypedTreeCache treeCache,
        HelperEvaluationContextBuilder contextBuilder,
        ILiveHelperValues values,
        IConfigView<DeviceState> devices,
        IConfigView<HelperState> helpers,
        IBusinessEvents events)
    {
        this.events = events;
        this.scopeFactory = scopeFactory;
        this.stateFeed = stateFeed;
        this.clock = clock;
        this.options = options;
        _dependencyWalker = dependencyWalker;
        _evaluationRequests = evaluationRequests;
        _treeCache = treeCache;
        _contextBuilder = contextBuilder;
        _values = values;
        _devices = devices;
        _helpers = helpers;
    }

    public async Task<HelperDto> CreateAsync(HelperCreateInput input, CancellationToken cancellationToken)
    {
        ValidateName(input.Name);

        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var count = await dbContext.Helpers.CountAsync(cancellationToken).ConfigureAwait(false);
        if (count >= options.Value.MaxHelpers)
            throw new HelperLimitReachedDomainException(
                $"Helper limit reached ({options.Value.MaxHelpers}).");

        await EnsureAttachedDeviceExistsAsync(dbContext, input, cancellationToken).ConfigureAwait(false);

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
            : HelperValueGrading.ValidateAndCoerceValue(input.Type, input.ValueJson, validatedConfig);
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
            await EnsureResultTermAsync(scope, input.ExpressionBody, declaredResult!, deps, cancellationToken)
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
                (input.Name, input.AttachedToLogicalDeviceId),
                async () =>
                {
                    dbContext.Helpers.Add(entity);
                    AddDependencyRows(dbContext, entity.Id, deps, now);
                    await NoteReferencesAsync(dbContext, [entity.Id, .. await ReadersOfNameAsync(dbContext, entity, cancellationToken)
                        .ConfigureAwait(false)], cancellationToken).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            dbContext.Helpers.Add(entity);
            await SaveNotingReadersAsync(dbContext, entity, [], cancellationToken).ConfigureAwait(false);
        }

        if (input.Type == HelperType.ExpressionDerived)
            await PublishDependencyRegistrationAsync(entity.Id, input.CreatedByUserId, deps, cancellationToken).ConfigureAwait(false);

        return ToDto(entity, deps.Count > 0 ? deps.ToList() : null);
    }

    private static async Task EnsureAttachedDeviceExistsAsync(
        ReeveDbContext dbContext, HelperCreateInput input, CancellationToken cancellationToken)
    {
        if (input.AttachedToLogicalDeviceId is not { } deviceId)
            return;

        if (!await dbContext.LogicalDevices.AnyAsync(d => d.Id == deviceId, cancellationToken).ConfigureAwait(false))
            throw new HelperInvalidValueDomainException($"Logical device '{deviceId}' not found for helper attachment.");
    }

    private async Task PublishDependencyRegistrationAsync(
        Guid entityId, Guid? actorUserId, IReadOnlySet<string> dependencies, CancellationToken cancellationToken)
    {
        _ = _evaluationRequests.RequestAsync(entityId);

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
        var validatedValue = newValueType is { } graded ? HelperValueGrading.ValidateAndCoerceValue(graded, input.ValueJson!, validatedConfig) : null;
        var now = clock.UtcNow;
        UpdateMetadata(dbContext, entity, input.DisplayName, validatedConfig, now);

        var oldTerm = HelperTerms.Of(entity);
        var newTerm = NewTermOf(newValueType, retyping, input);
        var termChanges = newTerm != oldTerm;
        using var proposal = newTerm is not null ? HelperResolver.Propose(entity.Id, newTerm) : null;

        IReadOnlySet<string>? newDeps = null;
        string? previousValue = null;
        var bodyChanged = input.ExpressionBody != null && input.ExpressionBody.Trim() != entity.ExpressionBody;
        if (entity.Type == HelperType.ExpressionDerived && (bodyChanged || declaring || retyping))
        {
            (newDeps, previousValue) = await UpdateExpressionAsync(
                scope, dbContext, entity, input, bodyChanged, declaring, retyping, proposal, termChanges, now, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            previousValue = await UpdateValueAsync(
                scope, dbContext, entity, input, newValueType, validatedValue, proposal, termChanges, now, cancellationToken)
                .ConfigureAwait(false);
        }

        await AnnounceUpdateAsync(entity, previousValue, newDeps, cancellationToken).ConfigureAwait(false);

        var depsForDto = newDeps?.ToList()
            ?? await dbContext.HelperExpressionDependencies
                .AsNoTracking()
                .Where(d => d.HelperId == id)
                .Select(d => d.DependencyKey)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

        var dto = ToDto(entity, depsForDto.Count > 0 ? depsForDto : null);
        if (previousValue is not null)
            return dto;

        var readings = await _values.ReadAnsweringAsync([id], cancellationToken).ConfigureAwait(false);
        return WithHeld(dto, readings.GetValueOrDefault(id));
    }

    private void UpdateMetadata(
        ReeveDbContext dbContext, Helper entity, string displayName, string config, DateTimeOffset now)
    {
        var previousDisplayName = entity.DisplayName;
        entity.UpdateMetadata(displayName, KeptIfEqual(entity.ConfigJson, config), now);
        if (entity.DisplayName != previousDisplayName)
        {
            events.Raise(dbContext, new ObjectRenamed(HomeObjectKind.Helper, entity.Id));
        }
    }

    private async Task AnnounceUpdateAsync(
        Helper entity, string? previousValue, IReadOnlySet<string>? newDependencies, CancellationToken cancellationToken)
    {
        if (previousValue is not null && entity.ValueJson != previousValue)
            await EmitChangeAsync(entity, previousValue, entity.ValueJson, cancellationToken).ConfigureAwait(false);

        if (newDependencies != null)
            await PublishDependencyRegistrationAsync(entity.Id, null, newDependencies, cancellationToken).ConfigureAwait(false);
    }

    private static string KeptIfEqual(string stored, string sent) =>
        JsonElement.DeepEquals(JsonElement.Parse(stored), JsonElement.Parse(sent)) ? stored : sent;

    private static void RefuseInvalidResultTypeChange(Helper entity, HelperUpdateInput input, bool changesResultType)
    {
        if (changesResultType && (entity.Type != HelperType.ExpressionDerived
                || !HelperResultTypes.TryParse(input.ResultType, out _)))
            throw new HelperInvalidValueDomainException(
                "Only an expression-derived helper has a result type, and it must be a valid one.");
    }

    private static string? NewTermOf(HelperType? newValueType, bool retyping, HelperUpdateInput input) =>
        newValueType is { } changed ? HelperTerms.Of(changed) : retyping ? input.ResultType : null;

    private async Task<(IReadOnlySet<string> Dependencies, string? PreviousValue)> UpdateExpressionAsync(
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
            await EnsureResultTermAsync(scope, body, declared, newDeps, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HelperInvalidValueDomainException ex) when (retyping)
        {
            throw new HelperInvalidValueDomainException($"The result type cannot change to {declared}: {ex.Message}");
        }

        if (declaring)
            entity.DeclareResultType(declared.ToString(), now);
        if (retyping)
            await RefuseUnlessDependentsAcceptAsync(scope, dbContext, entity, proposal!, termChanges, cancellationToken).ConfigureAwait(false);

        string? previousValue = null;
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
                if (retyping)
                {
                    var held = await RequireHeldAsync(id, cancellationToken).ConfigureAwait(false);
                    previousValue = held.ValueJson;
                    entity.ReplaceResultType(declared.ToString(), held.Version, now);
                    WriteValueWithItsType(dbContext, entity);
                }

                await NoteReferencesAsync(dbContext, [entity.Id], cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return (newDeps, previousValue);
    }

    private async Task<string?> UpdateValueAsync(
        IServiceScope scope,
        ReeveDbContext dbContext,
        Helper entity,
        HelperUpdateInput input,
        HelperType? newValueType,
        string? validatedValue,
        HelperTermProposal? proposal,
        bool termChanges,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (entity.Type == HelperType.ExpressionDerived && input.EvaluationDebounceMs is { } debounce)
            entity.SetExpression(entity.ExpressionBody, debounce, now);
        if (newValueType is not null)
        {
            await RefuseUnlessDependentsAcceptAsync(scope, dbContext, entity, proposal!, termChanges, cancellationToken).ConfigureAwait(false);
        }

        string? previousValue = null;
        if (newValueType is { } replacing)
        {
            var held = await RequireHeldAsync(entity.Id, cancellationToken).ConfigureAwait(false);
            previousValue = held.ValueJson;
            entity.ChangeValueType(replacing, validatedValue!, held.Version, now);
            WriteValueWithItsType(dbContext, entity);
        }

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return previousValue;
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
                    scope, reader.ExpressionBody, declared,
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

        IReadOnlyList<Guid> readers = HelperDependencyGraph.IsRelational(dbContext)
            ? await MissingReferenceReadersAsync(dbContext, entity, cancellationToken).ConfigureAwait(false)
            : [];
        dbContext.Helpers.Remove(entity);
        events.Raise(dbContext, new ObjectRemoved(HomeObjectKind.Helper, [id]));
        await SaveNotingReadersAsync(dbContext, entity, [id, .. readers], cancellationToken).ConfigureAwait(false);
        _treeCache.Remove(id);
    }

    private static async Task<IReadOnlyList<Guid>> MissingReferenceReadersAsync(
        ReeveDbContext dbContext, Helper entity, CancellationToken cancellationToken) =>
        [
            .. await ObjectMentions.HelpersAsync(dbContext, [entity.Id], cancellationToken).ConfigureAwait(false),
            .. await ReadersOfNameAsync(dbContext, entity, cancellationToken).ConfigureAwait(false),
        ];

    private static async Task<IReadOnlyList<Guid>> ReadersOfNameAsync(
        ReeveDbContext dbContext, Helper entity, CancellationToken cancellationToken)
    {
        if (entity.AttachedToLogicalDeviceId is not null)
            return [];

        var key = HelperDependencyKeys.HelperPrefix + entity.Name;
        return await dbContext.HelperExpressionDependencies.AsNoTracking()
            .Where(dependency => dependency.DependencyKey == key)
            .Select(dependency => dependency.HelperId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SaveNotingReadersAsync(
        ReeveDbContext dbContext, Helper entity, IReadOnlyCollection<Guid> readers,
        CancellationToken cancellationToken)
    {
        await using var transaction = await BeginDependencyWriteTransactionAsync(dbContext, cancellationToken).ConfigureAwait(false);
        IReadOnlyCollection<Guid> noted = readers.Count > 0
            ? readers
            : await ReadersOfNameAsync(dbContext, entity, cancellationToken).ConfigureAwait(false);
        await NoteReferencesAsync(dbContext, [.. noted.Distinct()], cancellationToken).ConfigureAwait(false);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task NoteReferencesAsync(
        ReeveDbContext dbContext, IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken)
    {
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (!HelperDependencyGraph.IsRelational(dbContext))
            return;

        await MissingReferenceNotes.NoteAsync(dbContext, null, events,
            HomeObjectKind.Helper, helperIds, clock.UtcNow, cancellationToken)
            .ConfigureAwait(false);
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
        return WithHeld(ToDto(entity, deps), await ReadHeldAsync(id, cancellationToken).ConfigureAwait(false));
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

        var readings = await _values.ReadAnsweringAsync([.. rows.Select(h => h.Id)], cancellationToken).ConfigureAwait(false);
        return rows.Select(h =>
        {
            depsByHelper.TryGetValue(h.Id, out var deps);
            var dto = ToDto(h, deps);
            return WithHeld(dto, readings.GetValueOrDefault(h.Id));
        }).ToArray();
    }

    public Task<IReadOnlyCollection<HelperDto>> ListReadingDeviceAsync(Guid logicalDeviceId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyCollection<HelperDto>>([]);

    public async Task<HelperValueChange> SetValueAsync(Guid id, string valueJson, CancellationToken cancellationToken) =>
        ChangeOf(id, await _values.SetAsync(id, valueJson, cancellationToken).ConfigureAwait(false));

    public async Task<HelperValueChange> IncrementAsync(Guid id, long delta, CancellationToken cancellationToken) =>
        ChangeOf(id, await _values.IncrementAsync(id, delta, cancellationToken).ConfigureAwait(false));

    private static HelperValueChange ChangeOf(Guid id, HelperAnswer answer) => answer switch
    {
        HelperAnswer.Held held => new HelperValueChange(id, held.Reading.ValueJson, held.Reading.UpdatedAtUtc, held.Reading.Version),
        HelperAnswer.Unknown => throw new HelperNotFoundDomainException($"Helper '{id}' not found."),
        HelperAnswer.NotACounter refused => throw new HelperNotACounterDomainException(
            $"Helper '{refused.Name}' is not a counter (type={refused.Type})."),
        HelperAnswer.InvalidValue refused => throw new HelperInvalidValueDomainException(refused.Message),
        _ => throw new InvalidOperationException($"Unknown helper answer {answer.GetType().Name}."),
    };

    private async Task<HelperReading?> ReadHeldAsync(Guid id, CancellationToken cancellationToken) =>
        (await _values.ReadAsync([id], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(id);

    private async Task<HelperReading> RequireHeldAsync(Guid id, CancellationToken cancellationToken) =>
        await ReadHeldAsync(id, cancellationToken).ConfigureAwait(false)
        ?? throw new HelperNotFoundDomainException($"Helper '{id}' not found.");

    private static HelperDto WithHeld(HelperDto row, HelperReading? held) =>
        held is null || held.Type.ToString() != row.Type || held.ResultType != row.ResultType
            ? row
            : row with
            {
                ValueJson = held.ValueJson,
                UpdatedAtUtc = held.UpdatedAtUtc > row.UpdatedAtUtc ? held.UpdatedAtUtc : row.UpdatedAtUtc,
                LastEvaluationStatus = held.Status.ToString(),
                LastEvaluationDetail = held.Detail,
                LastEvaluationStatusChangedAtUtc = held.StatusChangedAtUtc,
                Version = held.Version,
            };

    private static void WriteValueWithItsType(ReeveDbContext dbContext, Helper entity) =>
        dbContext.Entry(entity).Property(h => h.ValueJson).IsModified = true;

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
        (string Name, Guid? AttachedDeviceId)? added,
        Func<Task> mutate,
        CancellationToken cancellationToken)
    {
        await using var tx = await BeginDependencyWriteTransactionAsync(dbContext, cancellationToken).ConfigureAwait(false);

        var graph = await HelperDependencyGraph.LockAndReadAsync(dbContext, cancellationToken).ConfigureAwait(false);
        graph.Check(helperId, deps, added);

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

    private Task EmitChangeAsync(Helper entity, string previousValue, string newValue, CancellationToken cancellationToken)
        => HelperEventState.EmitChangeAsync(
            stateFeed,
            entity.Id,
            entity.Name,
            entity.AttachedToLogicalDeviceId,
            previousValue,
            newValue,
            clock.UtcNow,
            lateReportAtUtc: null,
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

    public async Task<HelperExpressionStorage> StoreExpressionAsync(
        string expressionBody, HelperDeviceVisibility visible, CancellationToken cancellationToken)
    {
        var uses = expressionBody.Length <= ExpressionLimits.MaxExpressionLength && Parses(expressionBody)
            ? HelperExpressionIds.DeviceUses(expressionBody)
            : [];
        if (uses.Count == 0)
            return new HelperExpressionStorage.Stored(expressionBody);

        var devices = LiveDevices();
        var segments = uses.Select(use => use.Device).ToHashSet(StringComparer.Ordinal);
        var ids = segments.Select(HelperIdSegment.Of).OfType<Guid>().ToHashSet();
        var candidates = devices
            .Where(device => ids.Contains(device.Id) || segments.Contains(device.FriendlyName))
            .Select(device => device.Id)
            .ToList();
        var shown = candidates.Count == 0
            ? new HashSet<Guid>()
            : await visible(candidates, cancellationToken).ConfigureAwait(false);
        var attached = shown.Count == 0 || uses.All(use => use.Helper is null)
            ? []
            : _helpers.Current.Helpers.Values
                .Where(helper => helper.AttachedDeviceId is { } owner && shown.Contains(owner))
                .ToList();

        return HelperExpressionIds.Store(expressionBody, uses, new HelperStorageDevices(
            devices.Select(device => device.Id).ToHashSet(),
            shown,
            devices.Where(device => shown.Contains(device.Id))
                .ToLookup(device => device.FriendlyName, device => device.Id, StringComparer.Ordinal),
            attached.ToLookup(helper => (helper.AttachedDeviceId!.Value, helper.Name), helper => helper.Id)));
    }

    public Task<HelperExpressionReads> ReadsOfExpressionAsync(string expressionBody, CancellationToken cancellationToken) =>
        Task.FromResult(ReadsOf(ReferencesIn(expressionBody)));

    private HelperExpressionReads ReadsOf(List<HelperReference> references)
    {
        if (references.Count == 0)
            return new HelperExpressionReads.Devices([]);

        var lookup = new HelperNameLookup(
            LiveDevices().Select(device => device.Id),
            _helpers.Current.Helpers.Values.Select(helper => (helper.Id, helper.Name, helper.AttachedDeviceId)));

        var read = new HashSet<Guid>();
        foreach (var reference in references)
        {
            if (lookup.DevicesReadBy(reference) is not { } behind)
                return new HelperExpressionReads.UnknownId();
            read.UnionWith(behind);
        }

        return new HelperExpressionReads.Devices(read);
    }

    private List<DeviceRecord> LiveDevices() =>
        _devices.Current.Devices.Values.Where(device => device.RetiredAtUtc is null).ToList();

    private List<HelperReference> ReferencesIn(string expressionBody)
    {
        if (string.IsNullOrWhiteSpace(expressionBody))
            return [];

        try
        {
            return [.. _dependencyWalker.DependenciesFromSource(expressionBody).Select(HelperReference.Of).OfType<HelperReference>()];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private async Task EnsureResultTermAsync(
        IServiceScope scope,
        string expressionBody,
        PortTerm declared,
        IReadOnlySet<string> dependencies,
        CancellationToken cancellationToken)
    {
        var expressionScope = await _contextBuilder
            .BuildAsync(scope.ServiceProvider.GetService<IHelperResolver>(), HelperDependencyKeys.DeviceSegments(dependencies), expressionBody, cancellationToken)
            .ConfigureAwait(false);
        var typed = ExpressionTyper.Type(expressionBody, expressionScope.Typing);
        if (typed.Tree is null)
            throw new HelperInvalidValueDomainException(
                typed.Refusal is { } refusal ? $"{refusal.RuleId}: {refusal.Message}" : "The expression does not type.");
        if (!HelperResultTypes.Admits(declared, typed.Tree.Term))
            throw new HelperInvalidValueDomainException(HelperResultTypes.Mismatch(declared, typed.Tree.Term));
    }

    private static bool Parses(string expressionBody)
    {
        try
        {
            ExpressionParser.Parse(expressionBody);
            return true;
        }
        catch (ExpressionSyntaxException)
        {
            return false;
        }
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
        ResultType: h.ResultType,
        Version: h.ValueVersion);
}
