namespace Reeve.Infrastructure.Devices.ModelChanges;

internal readonly record struct CollapseWindow(DayOfWeek Day, TimeOnly Start, TimeOnly End)
{
    public static double AllowedMinutes(IEnumerable<CollapseWindow> windows) => windows.Sum(window =>
        (window.End > window.Start ? window.End - window.Start : TimeSpan.FromHours(24) - (window.Start - window.End)).TotalMinutes);
}
