namespace Reeve.Infrastructure.Plugins.Wasm;

internal enum WasmBudgetVerdict
{
    Allowed,
    FirstDropInWindow,
    Dropped,
}

internal sealed record WasmBaselineImportLimits
{
    public static WasmBaselineImportLimits Default { get; } = new();

    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(1);

    public int AuditWritesPerWindow { get; init; } = 60;

    public int IssueRaisesPerWindow { get; init; } = 60;

    public int IssueClearsPerWindow { get; init; } = 60;

    public int LogLinesPerWindow { get; init; } = 600;
}

internal sealed class WasmBaselineImportBudget
{
    public WasmBaselineImportBudget(WasmBaselineImportLimits limits, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(time);
        AuditWrite = new WasmImportWindow(limits.AuditWritesPerWindow, limits.Window, time);
        IssueRaise = new WasmImportWindow(limits.IssueRaisesPerWindow, limits.Window, time);
        IssueClear = new WasmImportWindow(limits.IssueClearsPerWindow, limits.Window, time);
        Log = new WasmImportWindow(limits.LogLinesPerWindow, limits.Window, time);
    }

    public static WasmBaselineImportBudget CreateDefault() => new(WasmBaselineImportLimits.Default, TimeProvider.System);

    public WasmImportWindow AuditWrite { get; }

    public WasmImportWindow IssueRaise { get; }

    public WasmImportWindow IssueClear { get; }

    public WasmImportWindow Log { get; }
}

internal sealed class WasmImportWindow(int limit, TimeSpan length, TimeProvider time)
{
    private readonly System.Threading.Lock _gate = new();
    private DateTimeOffset _start = DateTimeOffset.MinValue;
    private int _used;
    private bool _dropped;

    public int Limit => limit;

    public TimeSpan Length => length;

    public WasmBudgetVerdict Take()
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (now - _start >= length)
            {
                _start = now;
                _used = 0;
                _dropped = false;
            }

            if (_used < limit)
            {
                _used++;
                return WasmBudgetVerdict.Allowed;
            }

            if (_dropped)
            {
                return WasmBudgetVerdict.Dropped;
            }

            _dropped = true;
            return WasmBudgetVerdict.FirstDropInWindow;
        }
    }
}
