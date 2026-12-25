using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests.PythonPlugins;

internal sealed record PythonPluginParts(string Library, string Packages, string PythonHome)
{
    public const string FaultField = "fault";

    private const string LibraryVariable = "REEVE_LIBRARY_DIR";
    private const string PackagesVariable = "REEVE_PYTHON_PACKAGES_DIR";
    private const string PythonVariable = "REEVE_PYTHON_HOME_DIR";
    private const string Launcher = "reeve_plugin_dev/launcher/linux-x64/python-plugin";

    private static readonly string Backend = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    public Version Python { get; } = Version.Parse(
        Path.GetFileName(Directory.GetFiles(Path.Combine(PythonHome, "lib"), "libpython3.*.so.1.0").Single())["libpython".Length..^".so.1.0".Length]);

    public static PythonPluginParts OrSkip()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64, "The package of this test is built for linux-x64 only.");
        return new PythonPluginParts(
            DirectoryOrSkip(LibraryVariable, "libreeve.so", "the published Reeve.PluginHost.Native"),
            DirectoryOrSkip(PackagesVariable, Launcher, "reeve-plugin and reeve-plugin-dev, installed into one directory"),
            DirectoryOrSkip(PythonVariable, "bin/python3", "a standalone Python"));
    }

    public async Task PrepareHostAsync()
    {
        var native = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "native")).FullName;
        File.Copy(Path.Combine(Library, "libreeve.so"), Path.Combine(native, "libreeve.so.1"), overwrite: true);
        using var build = Process.Start("sh", [Path.Combine(Backend, "native", "launch", "build.sh"), Path.Combine(native, "reeve-launch")]);
        await build.WaitForExitAsync();
        Assert.Equal(0, build.ExitCode);
    }

    public NativePackage Package(string version, Version minimumPython)
    {
        var package = new NativePackage
        {
            Version = version,
            RuntimeIdentifiers = [NativePackage.X64],
            Python = $$"""{"minimum":"{{minimumPython}}"}""",
            Configuration = [new PluginConfigField(FaultField, "Fault", PluginConfigFieldType.Text, false, false, null, null)],
        }.Built(_ => File.ReadAllBytes(Path.Combine(Packages, Launcher)));
        package.With($"{NativePackage.X64}/main.py", File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "python-plugin", "main.py")));
        var binding = Path.Combine(Packages, "reeve");
        foreach (var file in Directory.EnumerateFiles(binding, "*", SearchOption.AllDirectories).Where(static file => !file.EndsWith(".pyc", StringComparison.Ordinal)))
        {
            package.With($"{NativePackage.X64}/packages/reeve/{Path.GetRelativePath(binding, file)}", File.ReadAllBytes(file));
        }

        return package;
    }

    public (string Name, byte[] Content) PythonArchive()
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(PythonHome, "*", SearchOption.AllDirectories))
            {
                tar.WriteEntry(entry, "python/" + Path.GetRelativePath(PythonHome, entry));
            }
        }

        return ($"cpython-{Python}.1+20261215-x86_64-unknown-linux-gnu-install_only_stripped.tar.gz", packed.ToArray());
    }

    private static string DirectoryOrSkip(string variable, string expected, string content)
    {
        var directory = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(string.IsNullOrEmpty(directory), $"{variable} does not name the directory of {content}.");
        return File.Exists(Path.Combine(directory!, expected))
            ? directory!
            : throw new FileNotFoundException($"{variable} is '{directory}', which has no {expected}.");
    }
}
