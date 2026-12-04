using System.Security.Cryptography;
using System.Text;

namespace PluginForPool;

public static class FixtureProbe
{
    private const string MutexPrefix = "reeve-fixture-probe-";

    public static string LockName(string path) =>
        MutexPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path))));

    public static void Write(string path, string line)
    {
        using var mutex = new Mutex(false, LockName(path));
        try
        {
            mutex.WaitOne();
        }
        catch (AbandonedMutexException)
        {
        }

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
