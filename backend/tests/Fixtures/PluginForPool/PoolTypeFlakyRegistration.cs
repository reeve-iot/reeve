namespace PluginForPool;

public sealed class PoolTypeFlakyRegistration : ICustomFormatter
{
    public PoolTypeFlakyRegistration()
    {
        var mark = Environment.GetEnvironmentVariable("POOL_TYPE_FLAKY_MARK");
        if (mark is not null && !File.Exists(mark))
        {
            File.WriteAllText(mark, "failed once");
            throw new InvalidOperationException("first construction fails");
        }
    }

    public string Format(string? format, object? arg, IFormatProvider? formatProvider) => string.Empty;
}
