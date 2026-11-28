using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Reeve.Api.E2E;

public static class E2EPluginFixture
{
    public static readonly byte[] StubBinary = BuildStubAssembly();

    private static byte[] BuildStubAssembly()
    {
        var builder = new PersistedAssemblyBuilder(
            new AssemblyName("Reeve.E2E.PluginFixture") { Version = new Version(1, 0, 0, 0) },
            typeof(object).Assembly);
        var module = builder.DefineDynamicModule("Reeve.E2E.PluginFixture.dll");
        module.DefineType("E2EFixturePlaceholder", TypeAttributes.Public | TypeAttributes.Class).CreateType();

        using var stream = new MemoryStream();
        builder.Save(stream);
        return stream.ToArray();
    }

    public static readonly string StubBinarySha256Hex =
        Convert.ToHexString(SHA256.HashData(StubBinary)).ToLowerInvariant();

    public static readonly Regex AssetUrlPattern = new(
        @"^https://github\.com/[^/]+/[^/]+/releases/download/v[^/]+/[^/]+\.dll$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
}
