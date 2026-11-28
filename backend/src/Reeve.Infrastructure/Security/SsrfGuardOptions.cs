namespace Reeve.Infrastructure.Security;

public sealed class SsrfGuardOptions
{
    public const string SectionName = "SsrfGuard";

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);
}
