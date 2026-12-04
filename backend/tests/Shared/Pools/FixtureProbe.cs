using System.Security.Cryptography;
using System.Text;

namespace PluginForPool;

public static class FixtureProbe
{
    private const string MutexPrefix = "reeve-fixture-probe-";

    public static void Write(string path, string line)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path))));
        using var mutex = new Mutex(false, MutexPrefix + hash);
        mutex.WaitOne();
        try
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }
}
