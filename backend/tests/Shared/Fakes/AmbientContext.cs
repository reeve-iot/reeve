namespace Reeve.Tests.Shared;

internal sealed class AmbientContext
{
    private readonly AsyncLocal<bool> entered = new();

    public bool Entered => entered.Value;

    public IDisposable Enter()
    {
        entered.Value = true;
        return new Exit(this);
    }

    private sealed class Exit(AmbientContext context) : IDisposable
    {
        public void Dispose() => context.entered.Value = false;
    }
}
