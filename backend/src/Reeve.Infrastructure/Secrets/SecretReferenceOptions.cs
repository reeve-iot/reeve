namespace Reeve.Infrastructure.Secrets;

public sealed class SecretReferenceOptions
{
    public const string SectionName = "SecretReferences";
    public int RefreshIntervalSeconds { get; set; } = 900;
    public bool RequireReferences { get; set; }
}
