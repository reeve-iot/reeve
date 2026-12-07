using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Extensions.Logging.Abstractions;
using NSec.Cryptography;

namespace Reeve.PluginDev.TestSupport;

internal static class PackHarness
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void ClearAmbientReleaseRef()
    {
        Environment.SetEnvironmentVariable("GITHUB_REF_NAME", null);
        Environment.SetEnvironmentVariable("GITHUB_REF_TYPE", null);
    }

    public static async Task<(int ExitCode, string Error)> RunPackAsync(string project, string manifest, string output,
        PackCommand.ProcessRunner? runner, string[]? extra = null, bool addUnsigned = true)
    {
        extra ??= [];
        if (addUnsigned && !extra.Contains("--key") && !extra.Contains("--unsigned")) extra = [.. extra, "--unsigned"];
        var previous = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            var result = await PackCommand.RunAsync(["--project", project, "--manifest", manifest, "--out", output, .. extra], NullLogger.Instance, runner);
            return (result, captured.ToString());
        }
        finally { Console.SetError(previous); }
    }

    public static async Task<(string KeyPath, string PublicKey)> CreateKeyAsync(string directory, string name)
    {
        using var key = Key.Create(SignatureAlgorithm.Ed25519, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
        var keyPath = Path.Combine(directory, name + "-private.pem");
        await File.WriteAllBytesAsync(keyPath, key.Export(KeyBlobFormat.PkixPrivateKeyText));
        return (keyPath, Convert.ToBase64String(key.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
    }

    public static async Task<T> WithEnvironmentAsync<T>(string name, string? value, Func<Task<T>> body)
    {
        var previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
        try { return await body(); }
        finally { Environment.SetEnvironmentVariable(name, previous); }
    }

    public static Task WriteManifestAsync(string path, string floor, string version = "1.2.3") => File.WriteAllTextAsync(path, $$"""
        { "pluginTypeId": "fixture", "displayName": "Fixture", "version": "{{version}}", "dllAssetName": "FixturePlugin.dll", "minBackendVersion": "{{floor}}" }
        """);

    public static byte[] BuildAssembly(string name, string? framework = null)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        if (framework is not null)
            assembly.SetCustomAttribute(new CustomAttributeBuilder(
                typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!,
                [$".NETCoreApp,Version=v{framework[3..]}"]));
        assembly.DefineDynamicModule(name).DefineType("Type_" + name.Replace('.', '_'), TypeAttributes.Public | TypeAttributes.Class).CreateType();
        using var stream = new MemoryStream();
        assembly.Save(stream);
        return stream.ToArray();
    }
}
