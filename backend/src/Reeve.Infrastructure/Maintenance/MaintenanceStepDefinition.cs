namespace Reeve.Infrastructure.Maintenance;

public sealed record MaintenanceStepDefinition(string Name, TimeSpan? Period, TimeSpan? TimeLimit, Type Step);
