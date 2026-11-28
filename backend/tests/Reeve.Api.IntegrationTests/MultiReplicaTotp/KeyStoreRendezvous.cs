using System.Globalization;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Npgsql;
using Reeve.Infrastructure.Locks;

namespace Reeve.Api.IntegrationTests.MultiReplicaTotp;

internal sealed class KeyStoreRendezvous
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private const string LockProbe = """
        SELECT count(*) FROM pg_locks
        WHERE locktype = 'advisory' AND objsubid = 1
          AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
          AND classid::text = @high AND objid::text = @low
        """;

    private readonly int replicas;
    private readonly TimeSpan timeout;
    private readonly string connectionString;
    private readonly HashSet<string> readers = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private readonly ManualResetEventSlim allHaveRead = new(false);

    public KeyStoreRendezvous(int replicas, TimeSpan timeout, string connectionString)
    {
        this.replicas = replicas;
        this.timeout = timeout;
        this.connectionString = connectionString;
    }

    public bool ReleaseOnlyForQueuedPeer { get; set; }

    public IXmlRepository Wrap(string replica, IXmlRepository inner) => new RendezvousRepository(this, replica, inner);

    public void Reset()
    {
        lock (gate)
        {
            readers.Clear();
            allHaveRead.Reset();
        }
    }

    private void MarkRead(string replica)
    {
        lock (gate)
        {
            readers.Add(replica);
            if (readers.Count >= replicas)
            {
                allHaveRead.Set();
            }
        }
    }

    private void WaitForEveryReader(string replica)
    {
        MarkRead(replica);
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!allHaveRead.IsSet && !AnyReplicaIsAtTheKeyLock() && Environment.TickCount64 < deadline)
        {
            allHaveRead.Wait(PollInterval);
        }

        allHaveRead.Set();
    }

    private bool AnyReplicaIsAtTheKeyLock()
    {
        try
        {
            using var connection = new NpgsqlConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = ReleaseOnlyForQueuedPeer ? LockProbe + " AND NOT granted" : LockProbe;
            command.Parameters.AddWithValue("high", ((ulong)DataProtectionKeyAdvisoryLock.Key >> 32).ToString(CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("low", ((uint)DataProtectionKeyAdvisoryLock.Key).ToString(CultureInfo.InvariantCulture));
            return command.ExecuteScalar() is long holding && holding > 0;
        }
        catch (NpgsqlException)
        {
            return false;
        }
    }

    private sealed class RendezvousRepository(KeyStoreRendezvous rendezvous, string replica, IXmlRepository inner) : IXmlRepository
    {
        public IReadOnlyCollection<XElement> GetAllElements()
        {
            var elements = inner.GetAllElements();
            rendezvous.MarkRead(replica);
            return elements;
        }

        public void StoreElement(XElement element, string friendlyName)
        {
            rendezvous.WaitForEveryReader(replica);
            inner.StoreElement(element, friendlyName);
        }
    }
}
