namespace Reeve.Infrastructure.Devices.ModelChanges;

internal readonly record struct CollapseHelperRef(Guid Id, string Name);

internal static class CollapseHelperMoves
{
    public static (IReadOnlyList<CollapseHelperRef> Move, IReadOnlyList<CollapseHelperRef> Stay) Choose(
        IReadOnlyList<CollapseHelperRef> candidates, ISet<string> takenOnNewDevice)
    {
        var move = new List<CollapseHelperRef>();
        var stay = new List<CollapseHelperRef>();
        foreach (var helper in candidates.OrderBy(item => item.Name, StringComparer.Ordinal).ThenBy(item => item.Id))
            (takenOnNewDevice.Add(helper.Name) ? move : stay).Add(helper);
        return (move, stay);
    }
}
