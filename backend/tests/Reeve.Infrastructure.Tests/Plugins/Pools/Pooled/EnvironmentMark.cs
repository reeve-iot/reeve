namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class EnvironmentMark : IDisposable
{
    private readonly string name;

    public EnvironmentMark(string name, string value = "set")
    {
        this.name = name;
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose() => Environment.SetEnvironmentVariable(name, null);
}
