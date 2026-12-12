using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Expressions;
using Reeve.Domain.Entities;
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

    internal static bool TryRead(Helper helper, out object? value)
    {
        if (helper.Type == HelperType.ExpressionDerived)
        {
            value = null;
            return HelperResultTypes.TryParse(helper.ResultType, out var declared)
                && HelperResultTypes.TryRead(helper.ValueJson, declared, out value);
        }

        var raw = helper.ValueJson ?? string.Empty;
        switch (helper.Type)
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

public sealed class HelperResolver : IHelperResolver
{
    private static readonly AsyncLocal<HelperTermProposal?> Proposed = new();

    private readonly IServiceScopeFactory scopeFactory;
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

    public HelperResolver(IServiceScopeFactory scopeFactory, ILogger<HelperResolver> logger)
    {
        this.scopeFactory = scopeFactory;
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
        IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
    {
        var found = await FindAsync(paths, cancellationToken).ConfigureAwait(false);
        var values = new Dictionary<HelperPath, object?>();
        foreach (var path in paths)
        {
            if (!found.TryGetValue(path, out var helper) || HelperTerms.Of(helper) is null)
            {
                logger.LogWarning("helper_reference_unresolved: ${{helper.{Path}}}", path);
                continue;
            }

            if (HelperTerms.TryRead(helper, out var value))
                values[path] = value;
        }

        return values;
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
        var devices = deviceNames.ToList();
        var attached = attachedNames.ToList();
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await (from h in dbContext.Helpers.AsNoTracking()
                          join d in dbContext.LogicalDevices.AsNoTracking() on h.AttachedToLogicalDeviceId equals d.Id into owners
                          from d in owners.DefaultIfEmpty()
                          where (h.AttachedToLogicalDeviceId == null && standalone.Contains(h.Name))
                                || (d != null && d.RetiredAtUtc == null && devices.Contains(d.FriendlyName) && attached.Contains(h.Name))
                          select new { Helper = h, DeviceName = d == null ? null : d.FriendlyName })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var byKey = rows.ToLookup(row => ((string?)row.DeviceName, row.Helper.Name));
        foreach (var path in paths)
        {
            var key = path.Segments.Count switch
            {
                1 => ((string?)null, path.Segments[0]),
                2 => (path.Segments[0], path.Segments[1]),
                _ => default((string?, string)?),
            };
            if (key is not { } lookup)
                continue;

            var matches = byKey[lookup];
            if (matches.Take(2).Count() == 1)
                found[path] = matches.First().Helper;
        }

        return found;
    }
}
