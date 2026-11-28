namespace Reeve.Infrastructure.Configuration;

public sealed class ApplicationOptions
{
    public const string SectionName = "Application";

    public string? BaseUrl { get; init; }
}
