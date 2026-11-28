namespace Reeve.Infrastructure.Auditing;

internal static class AutoUpdateAuditScope
{
    private static readonly AsyncLocal<bool> Active = new();

    public static bool IsActive => Active.Value;

    public static IDisposable Enter()
    {
        var outer = Active.Value;
        Active.Value = true;
        return new Exit(outer);
    }

    private sealed class Exit(bool outer) : IDisposable
    {
        public void Dispose() => Active.Value = outer;
    }
}
