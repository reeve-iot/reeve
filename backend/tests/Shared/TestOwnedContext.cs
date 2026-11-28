using Reeve.Cluster;

namespace Reeve.Tests.Shared;

public sealed class TestOwnedContext(string kind = "test-unit") : OwnedContext
{
    private int checks;
    private volatile bool revoked;

    public Action<int>? OnCheck { get; set; }

    public int Checks => Volatile.Read(ref checks);

    public void Revoke() => revoked = true;

    public override string Kind => kind;

    public override string Key => kind;

    public override long Token => 1;

    public override IGeneration Configuration => throw new NotSupportedException();

    public override void EnsureOwner()
    {
        var n = Interlocked.Increment(ref checks);
        if (revoked)
        {
            throw new OwnershipLostException();
        }

        OnCheck?.Invoke(n);
    }

    public override Task EndAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
