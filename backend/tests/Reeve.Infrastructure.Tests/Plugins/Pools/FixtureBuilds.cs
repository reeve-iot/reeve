using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class FixtureBuilds : IDisposable
{
    private readonly List<string> directories = [];

    public string Copy(string fixtureName, byte[]? appended)
    {
        var directory = Directory.CreateTempSubdirectory("pooled-engine-").FullName;
        directories.Add(directory);
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(PoolFixtureAssemblies.PathOf(fixtureName))!))
        {
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)), overwrite: true);
        }

        var assembly = Path.Combine(directory, fixtureName + ".dll");
        if (appended is not null)
        {
            using var stream = new FileStream(assembly, FileMode.Append, FileAccess.Write);
            stream.Write(appended);
        }

        return assembly;
    }

    public void Dispose()
    {
        foreach (var directory in directories)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
