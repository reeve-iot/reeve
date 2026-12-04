using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Reeve.PluginDev.TestSupport;

internal static class CompiledAssemblies
{
    public static byte[] Compile(string assemblyName, string source, Platform platform = Platform.AnyCpu, IEnumerable<string>? extraReferences = null)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Concat(extraReferences ?? [])
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, platform: platform));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        emitted.Success.Should().BeTrue(string.Join('\n', emitted.Diagnostics));
        return stream.ToArray();
    }
}
