namespace Reeve.Infrastructure.Configuration;

public sealed class ClientFeaturesOptions
{
    public const string SectionName = "Features";

    public bool MatterBridge { get; init; }
}
