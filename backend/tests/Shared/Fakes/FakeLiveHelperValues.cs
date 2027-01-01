using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Tests.Shared;

internal sealed class FakeLiveHelperValues(IServiceScopeFactory stored) : ILiveHelperValues
{
    private readonly Lock gate = new();
    private readonly List<Guid[]> reads = [];
    private readonly List<Guid[]> resets = [];
    private readonly List<(Guid Helper, Guid Execution, long Sequence)> attached = [];
    private readonly List<(Guid Helper, Guid Execution, long Sequence)> detached = [];

    public Dictionary<Guid, HelperReading> Held { get; } = [];

    public Exception? Failure { get; set; }

    public Guid[][] Reads
    {
        get
        {
            lock (gate)
            {
                return [.. reads];
            }
        }
    }

    public Guid[][] Resets
    {
        get
        {
            lock (gate)
            {
                return [.. resets];
            }
        }
    }

    public Task<IReadOnlyDictionary<Guid, HelperReading>> ReadAsync(
        IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            reads.Add([.. helperIds]);
        }

        return Failure is null ? Task.FromResult(Read(helperIds)) : Task.FromException<IReadOnlyDictionary<Guid, HelperReading>>(Failure);
    }

    public Task<IReadOnlyDictionary<Guid, HelperReading>> ReadAnsweringAsync(
        IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken) =>
        Task.FromResult(Failure is null ? Read(helperIds) : new Dictionary<Guid, HelperReading>());

    public Task<HelperAnswer> SetAsync(Guid helperId, string valueJson, CancellationToken cancellationToken) =>
        Task.FromResult(Change(helperId, helper =>
        {
            try
            {
                return (HelperValueGrading.ValidateAndCoerceValue(helper.Type, valueJson, helper.ConfigJson), null);
            }
            catch (HelperInvalidValueDomainException refusal)
            {
                return (null, new HelperAnswer.InvalidValue(refusal.Message));
            }
        }));

    public Task<HelperAnswer> IncrementAsync(Guid helperId, long delta, CancellationToken cancellationToken) =>
        Task.FromResult(Change(helperId, helper => helper.Type == HelperType.Counter
            ? (HelperValueGrading.Increment(helper.ValueJson, delta, helper.ConfigJson), null)
            : (null, new HelperAnswer.NotACounter(helper.Name, helper.Type))));

    public Task ResetAsync(IReadOnlyCollection<Guid> helperIds)
    {
        lock (gate)
        {
            resets.Add([.. helperIds]);
        }

        return Task.CompletedTask;
    }

    public (Guid Helper, Guid Execution, long Sequence)[] Attached
    {
        get
        {
            lock (gate)
            {
                return [.. attached];
            }
        }
    }

    public (Guid Helper, Guid Execution, long Sequence)[] Detached
    {
        get
        {
            lock (gate)
            {
                return [.. detached];
            }
        }
    }

    public Task AttachAsync(Guid helperId, Guid executionId, long waitSequence)
    {
        lock (gate)
        {
            attached.Add((helperId, executionId, waitSequence));
        }

        return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
    }

    public Task DetachAsync(Guid helperId, Guid executionId, long waitSequence)
    {
        lock (gate)
        {
            detached.Add((helperId, executionId, waitSequence));
        }

        return Task.CompletedTask;
    }

    private HelperAnswer Change(Guid helperId, Func<Helper, (string? Value, HelperAnswer? Refusal)> next)
    {
        using var scope = stored.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var helper = database.Helpers.SingleOrDefault(row => row.Id == helperId);
        if (helper is null)
        {
            return new HelperAnswer.Unknown();
        }

        var (value, refusal) = next(helper);
        if (refusal is not null)
        {
            return refusal;
        }

        var entry = database.Entry(helper);
        entry.Property(row => row.ValueJson).CurrentValue = value!;
        entry.Property(row => row.UpdatedAtUtc).CurrentValue = DateTimeOffset.UtcNow;
        database.SaveChanges();
        return new HelperAnswer.Held(ReadingOf(helper));
    }

    private IReadOnlyDictionary<Guid, HelperReading> Read(IReadOnlyCollection<Guid> helperIds)
    {
        using var scope = stored.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = database.Helpers.AsNoTracking().Where(row => helperIds.Contains(row.Id)).ToList();
        return rows.ToDictionary(row => row.Id, row => Held.GetValueOrDefault(row.Id) ?? ReadingOf(row));
    }

    private static HelperReading ReadingOf(Helper helper) => new(
        helper.Type, helper.ResultType, helper.ValueJson, helper.UpdatedAtUtc, helper.LastEvaluationStatus,
        helper.LastEvaluationDetail, helper.LastEvaluationStatusChangedAtUtc, helper.ValueVersion);
}
