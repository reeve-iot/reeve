using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Persistence.SeedData.DemoContent;

internal sealed record DemoAutomationSeed(Guid Id, string Name, string Description, Guid WorkflowId);

internal static class DemoAutomationMatch
{
    public static IReadOnlyDictionary<Guid, Automation> Owned(IEnumerable<DemoAutomationSeed> pending, IReadOnlyCollection<Automation> candidates)
    {
        var byId = candidates.ToDictionary(automation => automation.Id);
        var unclaimed = candidates.ToList();
        var owned = new Dictionary<Guid, Automation>();
        var items = pending.ToList();
        foreach (var item in items)
        {
            if (!byId.TryGetValue(item.Id, out var automation)) continue;
            owned[item.Id] = automation;
            unclaimed.Remove(automation);
        }

        foreach (var item in items.Where(item => !owned.ContainsKey(item.Id)))
        {
            var automation = unclaimed.FirstOrDefault(candidate => candidate.Name == item.Name
                && candidate.Description == item.Description && candidate.WorkflowId == item.WorkflowId);
            if (automation is null) continue;
            owned[item.Id] = automation;
            unclaimed.Remove(automation);
        }

        return owned;
    }
}
