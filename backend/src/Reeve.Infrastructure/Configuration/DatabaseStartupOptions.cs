namespace Reeve.Infrastructure.Configuration;

public sealed class DatabaseStartupOptions
{
    public const string SectionName = "Database:Startup";

    public bool RunMigrationsOnStartup { get; init; } = true;
}
