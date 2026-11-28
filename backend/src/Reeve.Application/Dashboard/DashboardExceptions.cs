namespace Reeve.Application.Dashboard;

public sealed class DashboardNotFoundException(Guid dashboardId) : Exception($"Dashboard '{dashboardId}' was not found.")
{
    public Guid DashboardId { get; } = dashboardId;
}

public sealed class DashboardAccessDeniedException(Guid? dashboardId = null) : Exception(dashboardId.HasValue ? $"Access denied to dashboard '{dashboardId.Value}'." : "Access denied.")
{
    public Guid? DashboardId { get; } = dashboardId;
}
