using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Tests.Shared;

internal sealed class NativePackage
{
    public const string TypeId = "acme-switch";
    public const string Executable = "acme-switch";
    public const string X64 = PluginRuntimeIdentifiers.LinuxX64;
    public const string Arm64 = PluginRuntimeIdentifiers.LinuxArm64;

    private const string DisplayName = "Acme Switch";

    private static PluginDeclaration Declaration(string displayName, IReadOnlyList<PluginConfigField> configuration) => PluginDeclarations.Of(new PluginTypeDescriptor(
        TypeId,
        new PluginFactoryDescriptor(displayName, "Switches over the network", PluginCategory.InputOutput, configuration, [], [], [], [], false),
        new PluginPartsDescriptor([], [])));

    private readonly SortedDictionary<string, byte[]> files = new(StringComparer.Ordinal);

    public string Version { get; init; } = "1.0.0";

    public string Name { get; init; } = Executable;

    public IReadOnlyList<string> RuntimeIdentifiers { get; init; } = [X64, Arm64];

    public string? Python { get; init; }

    public IReadOnlyList<PluginConfigField> Configuration { get; init; } = [];

    public static byte[] Elf(string runtimeIdentifier, byte marker = 0, string glibc = "2.34")
    {
        const int Header = 64, ProgramHeader = 56;
        var isArm = runtimeIdentifier == Arm64;
        var loader = Encoding.ASCII.GetBytes((isArm ? "/lib/ld-linux-aarch64.so.1" : "/lib64/ld-linux-x86-64.so.2") + "\0");
        const string LibraryName = "\0" + NativeBuildCheck.HostLibrary + "\0";
        var names = Encoding.ASCII.GetBytes(LibraryName + "GLIBC_" + glibc + "\0");
        uint[] versions = [0x0001_0001, 1, 16, 0, 0, 0, (uint)LibraryName.Length, 0];
        var loaderAt = Header + (3 * ProgramHeader);
        var namesAt = loaderAt + loader.Length;
        var versionsAt = namesAt + names.Length;
        var dynamicAt = versionsAt + (versions.Length * sizeof(uint));
        ulong[] dynamic = [1, 1, 5, (ulong)namesAt, 0x6ffffffe, (ulong)versionsAt, 0x6fffffff, 1, 0, 0];

        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write([0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, marker]);
        writer.Write((ushort)3);
        writer.Write((ushort)(isArm ? 183 : 62));
        writer.Write(1);
        writer.Write(0UL);
        writer.Write((ulong)Header);
        writer.Write(0UL);
        writer.Write(0);
        writer.Write((ushort)Header);
        writer.Write((ushort)ProgramHeader);
        writer.Write((ushort)3);
        writer.Write(new byte[Header - (int)output.Length]);
        var end = dynamicAt + (dynamic.Length * sizeof(ulong));
        foreach (var (type, at, length) in new[] { (1, 0, end), (3, loaderAt, loader.Length), (2, dynamicAt, end - dynamicAt) })
        {
            writer.Write(type);
            writer.Write(4);
            writer.Write((ulong)at);
            writer.Write((ulong)at);
            writer.Write((ulong)at);
            writer.Write((ulong)length);
            writer.Write((ulong)length);
            writer.Write(1UL);
        }

        writer.Write(loader);
        writer.Write(names);
        foreach (var value in versions)
        {
            writer.Write(value);
        }

        foreach (var value in dynamic)
        {
            writer.Write(value);
        }

        return output.ToArray();
    }

    public static byte[] PluginFile(string pluginTypeId, string version, string executable, string displayName = DisplayName, string? python = null, IReadOnlyList<PluginConfigField>? configuration = null) =>
        Encoding.UTF8.GetBytes(new NativePluginFile(pluginTypeId, version, executable, Declaration(displayName, configuration ?? [])) { Python = Requirement(python) }.ToJson());

    private static PythonRequirement? Requirement(string? python) =>
        python is null ? null : PythonRequirement.Read(JsonSerializer.SerializeToElement(new JsonObject { ["python"] = JsonNode.Parse(python) }));

    public NativePackage With(string path, byte[] content)
    {
        files[path] = content;
        return this;
    }

    public NativePackage Without(string path)
    {
        files.Remove(path);
        return this;
    }

    public NativePackage Built(byte marker = 0) => Built(runtimeIdentifier => Elf(runtimeIdentifier, marker));

    public NativePackage Built(Func<string, byte[]> executable)
    {
        foreach (var runtimeIdentifier in RuntimeIdentifiers)
        {
            With($"{runtimeIdentifier}/{Name}", executable(runtimeIdentifier));
            With($"{runtimeIdentifier}/{NativePluginFile.FileName}", PluginFile(TypeId, Version, Name, python: Python, configuration: Configuration));
        }

        return this;
    }

    public byte[] Layer()
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path)
                {
                    DataStream = new MemoryStream(content),
                    ModificationTime = DateTimeOffset.UnixEpoch,
                });
            }
        }

        return output.ToArray();
    }

    public void WriteTo(string directory)
    {
        foreach (var (path, content) in files)
        {
            var target = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, content);
        }
    }

    public string Manifest(MLDsa? key = null)
    {
        var manifest = new JsonObject
        {
            ["pluginTypeId"] = TypeId,
            ["displayName"] = DisplayName,
            ["version"] = Version,
            ["executable"] = Name,
            ["builds"] = new JsonArray([.. RuntimeIdentifiers.Select(runtimeIdentifier => new JsonObject
            {
                ["runtimeIdentifier"] = runtimeIdentifier,
                ["sha256"] = Hash(files[$"{runtimeIdentifier}/{Name}"]),
                ["minSdkVersion"] = "1.0.0",
            })]),
            [PluginDeclarationSchema.Member] = PluginDeclarations.ToNode(Declaration(DisplayName, Configuration)),
        };
        if (Python is not null)
        {
            manifest["python"] = JsonNode.Parse(Python);
        }

        if (key is not null)
        {
            Sign(manifest, key);
        }

        return manifest.ToJsonString();
    }

    public static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private void Sign(JsonObject manifest, MLDsa key)
    {
        var unsigned = manifest.ToJsonString();
        foreach (var build in manifest["builds"]!.AsArray())
        {
            var runtimeIdentifier = build!["runtimeIdentifier"]!.GetValue<string>();
            var prefix = runtimeIdentifier + "/";
            var digest = PluginBuildDigest.DigestOf(files
                .Where(file => file.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(file => (Hash(file.Value), file.Key[prefix.Length..])));
            build["signature"] = Convert.ToBase64String(
                key.SignData(PluginBuildDigest.Payload(digest, PluginManifestDigest.Compute(unsigned, runtimeIdentifier))));
        }
    }
}
