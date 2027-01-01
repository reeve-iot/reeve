using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Expressions;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers;

public static class HelperTerms
{
    public static string? Of(HelperType type) => type switch
    {
        HelperType.Boolean => "Boolean",
        HelperType.Number => "Number",
        HelperType.Counter => "Int",
        HelperType.DateTime => "Int",
        _ => null,
    };

    public static string? Of(Helper helper) => Of(helper.Type, helper.ResultType);

    public static string? Of(HelperType type, string? resultType) =>
        type == HelperType.ExpressionDerived
            ? HelperResultTypes.TryParse(resultType, out var declared) ? declared.ToString() : null
            : Of(type);

    internal static bool TryRead(HelperType type, string? resultType, string? valueJson, out object? value)
    {
        if (type == HelperType.ExpressionDerived)
        {
            value = null;
            return HelperResultTypes.TryParse(resultType, out var declared)
                && HelperResultTypes.TryRead(valueJson, declared, out value);
        }

        var raw = valueJson ?? string.Empty;
        switch (type)
        {
            case HelperType.Boolean when raw is "true" or "false":
                value = raw == "true";
                return true;
            case HelperType.Number when double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                                        && double.IsFinite(number):
                value = number;
                return true;
            case HelperType.Counter or HelperType.DateTime
                when long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole):
                value = whole;
                return true;
            default:
                value = null;
                return false;
        }
    }
}

public sealed class HelperTermProposal : IDisposable
{
    private int asked;
    private volatile bool withdrawn;

    internal HelperTermProposal(Guid helperId, string term)
    {
        HelperId = helperId;
        Term = term;
    }

    public Guid HelperId { get; }

    public string Term { get; }

    internal void Asked() => Volatile.Write(ref asked, 1);

    internal bool TakeAsked() => Interlocked.Exchange(ref asked, 0) == 1;

    internal bool Withdrawn => withdrawn;

    public void Dispose()
    {
        withdrawn = true;
        HelperResolver.Withdraw(this);
    }
}

public sealed class HelperResolver : IHelperResolver, IHelperIds
{
    private static readonly AsyncLocal<HelperTermProposal?> Proposed = new();

    private readonly IServiceScopeFactory scopeFactory;
    private readonly ILiveHelperValues values;
    private readonly IConfigView<HelperState> helpers;
    private readonly IConfigView<DeviceState> devices;
    private readonly ILogger<HelperResolver> logger;

    public static HelperTermProposal Propose(Guid helperId, string term)
    {
        if (Proposed.Value is { Withdrawn: false })
            throw new InvalidOperationException("A helper term is already proposed in this flow.");
        return Proposed.Value = new HelperTermProposal(helperId, term);
    }

    internal static void Withdraw(HelperTermProposal proposal)
    {
        if (ReferenceEquals(Proposed.Value, proposal))
            Proposed.Value = null;
    }

    public HelperResolver(
        IServiceScopeFactory scopeFactory,
        ILiveHelperValues values,
        IConfigView<HelperState> helpers,
        IConfigView<DeviceState> devices,
        ILogger<HelperResolver> logger)
    {
        this.scopeFactory = scopeFactory;
        this.values = values;
        this.helpers = helpers;
        this.devices = devices;
        this.logger = logger;
    }

    public async ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
        IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
    {
        var found = await FindAsync(paths, cancellationToken).ConfigureAwait(false);
        var proposal = Proposed.Value is { Withdrawn: false } live ? live : null;
        var answers = new Dictionary<HelperPath, NamespacePathCheckAnswer>();
        foreach (var path in paths)
        {
            if (!found.TryGetValue(path, out var helper))
            {
                answers[path] = NamespacePathCheckAnswer.No;
                continue;
            }

            if (proposal is not null && helper.Id == proposal.HelperId)
            {
                proposal.Asked();
                answers[path] = new NamespacePathCheckAnswer(NamespacePathCheck.Yes, proposal.Term);
                continue;
            }

            answers[path] = HelperTerms.Of(helper) is { } term
                ? new NamespacePathCheckAnswer(NamespacePathCheck.Yes, term)
                : NamespacePathCheckAnswer.No;
        }

        return answers;
    }

    public async ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
        IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
        Values(paths, await ReadHeldAsync(paths, cancellationToken).ConfigureAwait(false));

    internal async Task<Dictionary<HelperPath, HelperReading>> ReadHeldAsync(
        IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
        (await FindHeldAsync(paths, cancellationToken).ConfigureAwait(false))
            .ToDictionary(pair => pair.Key, pair => pair.Value.Reading);

    public async Task<IReadOnlyDictionary<HelperPath, Guid>> ResolveIdsAsync(
        IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
        (await FindHeldAsync(paths, cancellationToken).ConfigureAwait(false))
            .ToDictionary(pair => pair.Key, pair => pair.Value.Id);

    private async Task<Dictionary<HelperPath, (Guid Id, HelperReading Reading)>> FindHeldAsync(
        IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
    {
        var found = new Dictionary<HelperPath, (Guid Id, HelperReading Reading)>();
        await ReadIntoAsync(found, Resolve(paths, LookupInViews()), cancellationToken).ConfigureAwait(false);

        var unanswered = paths.Where(path => !found.ContainsKey(path)).ToArray();
        var rows = await FindAsync(unanswered, cancellationToken).ConfigureAwait(false);
        await ReadIntoAsync(found, rows.ToDictionary(pair => pair.Key, pair => pair.Value.Id), cancellationToken)
            .ConfigureAwait(false);
        return found;
    }

    internal Dictionary<HelperPath, object?> Values(
        IReadOnlyCollection<HelperPath> paths, IReadOnlyDictionary<HelperPath, HelperReading> readings)
    {
        var resolved = new Dictionary<HelperPath, object?>();
        foreach (var path in paths)
        {
            if (!readings.TryGetValue(path, out var reading) || HelperTerms.Of(reading.Type, reading.ResultType) is null)
            {
                logger.LogWarning("helper_reference_unresolved: ${{helper.{Path}}}", path);
                continue;
            }

            if (HelperTerms.TryRead(reading.Type, reading.ResultType, reading.ValueJson, out var value))
                resolved[path] = value;
        }

        return resolved;
    }

    private async Task ReadIntoAsync(
        Dictionary<HelperPath, (Guid Id, HelperReading Reading)> found, Dictionary<HelperPath, Guid> ids,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
            return;

        var held = await values.ReadAsync([.. ids.Values.Distinct()], cancellationToken).ConfigureAwait(false);
        foreach (var (path, id) in ids)
        {
            if (held.TryGetValue(id, out var reading))
                found[path] = (id, reading);
        }
    }

    private HelperNameLookup LookupInViews()
    {
        var known = helpers.TryGet()?.Helpers.Values ?? [];
        var deviceState = devices.TryGet();
        var owners = new List<(Guid Id, string Name)>();
        foreach (var record in known)
        {
            if (record.AttachedDeviceId is { } deviceId && deviceState is not null
                && deviceState.TryGetRecord(deviceId, out var device) && device.RetiredAtUtc is null)
            {
                owners.Add((deviceId, device.FriendlyName));
            }
        }

        return new HelperNameLookup(owners, known.Select(record => (record.Id, record.Name, record.AttachedDeviceId)));
    }

    private static Dictionary<HelperPath, Guid> Resolve(IReadOnlyCollection<HelperPath> paths, HelperNameLookup lookup)
    {
        var found = new Dictionary<HelperPath, Guid>();
        foreach (var path in paths)
        {
            if (HelperReference.Of(path) is { } reference && lookup.Find(reference) is HelperTarget.Found target)
                found[path] = target.Id;
        }

        return found;
    }

    private static void CollectNames(
        IReadOnlyCollection<HelperPath> paths,
        HashSet<string> standaloneNames,
        HashSet<string> deviceNames,
        HashSet<string> attachedNames)
    {
        foreach (var path in paths)
        {
            switch (path.Segments.Count)
            {
                case 1:
                    standaloneNames.Add(path.Segments[0]);
                    break;
                case 2:
                    deviceNames.Add(path.Segments[0]);
                    attachedNames.Add(path.Segments[1]);
                    break;
            }
        }
    }

    private async Task<Dictionary<HelperPath, Helper>> FindAsync(
        IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
    {
        var standaloneNames = new HashSet<string>(StringComparer.Ordinal);
        var deviceNames = new HashSet<string>(StringComparer.Ordinal);
        var attachedNames = new HashSet<string>(StringComparer.Ordinal);
        CollectNames(paths, standaloneNames, deviceNames, attachedNames);

        var found = new Dictionary<HelperPath, Helper>();
        if (standaloneNames.Count == 0 && deviceNames.Count == 0)
            return found;

        var standalone = standaloneNames.ToList();
        var ownerNames = deviceNames.ToList();
        var attached = attachedNames.ToList();
        var ids = standalone.Select(HelperIdSegment.Of).OfType<Guid>().ToList();
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await (from h in dbContext.Helpers.AsNoTracking()
                          join d in dbContext.LogicalDevices.AsNoTracking() on h.AttachedToLogicalDeviceId equals d.Id into owners
                          from d in owners.DefaultIfEmpty()
                          where ids.Contains(h.Id)
                                || (h.AttachedToLogicalDeviceId == null && standalone.Contains(h.Name))
                                || (d != null && d.RetiredAtUtc == null && ownerNames.Contains(d.FriendlyName) && attached.Contains(h.Name))
                          select new
                          {
                              Helper = h,
                              DeviceName = d == null || d.RetiredAtUtc != null ? null : d.FriendlyName,
                          })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var lookup = new HelperNameLookup(
            rows.Where(row => row.DeviceName != null).Select(row => (row.Helper.AttachedToLogicalDeviceId!.Value, row.DeviceName!)),
            rows.Select(row => (row.Helper.Id, row.Helper.Name, row.Helper.AttachedToLogicalDeviceId)));
        var byId = rows.ToDictionary(row => row.Helper.Id, row => row.Helper);
        foreach (var (path, id) in Resolve(paths, lookup))
            found[path] = byId[id];

        return found;
    }
}
