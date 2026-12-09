namespace Reeve.Infrastructure.Configuration;

public sealed class DemoModeOptions
{
    public const string SectionName = "Bootstrap:DemoMode";

    public bool Enabled { get; set; } = false;
}
