using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Scripting;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Scripting;

public sealed class CSharpScriptCompiler : IDisposable
{
    private const int DefaultCapacity = 128;
    private readonly int _capacity;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _recency = new();
    private int _compileCount;

    public CSharpScriptCompiler() : this(DefaultCapacity) { }

    internal CSharpScriptCompiler(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
    }

    internal int CompileCount => Volatile.Read(ref _compileCount);

    private static readonly ScriptOptions SharedOptions = ScriptOptions.Default
        .WithReferences(CSharpScriptEnvironment.ReferencedAssemblies)
        .WithImports(CSharpScriptEnvironment.Imports);

    public Task<ScriptCompilationResult> CompileAsync(string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code))
            return Task.FromResult(new ScriptCompilationResult { Success = false });

        var hash = ComputeHash(code);

        lock (_cacheGate)
        {
            if (_cache.TryGetValue(hash, out var node))
            {
                _recency.Remove(node);
                _recency.AddFirst(node);
                return Task.FromResult(new ScriptCompilationResult { Success = true, CodeHash = hash, Script = node.Value.Script });
            }
        }

        return Task.Run(() =>
        {
            Interlocked.Increment(ref _compileCount);
            var compilation = CSharpScript.Create<object>(code, SharedOptions, typeof(CSharpScriptContext)).GetCompilation();
            var diagnostics = RefusedReferenceDirectives(compilation, cancellationToken)
                .Concat(compilation.GetDiagnostics(cancellationToken)
                    .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
                .ToArray();

            if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                return new ScriptCompilationResult
                {
                    Success = false,
                    Diagnostics = diagnostics,
                    CodeHash = hash
                };
            }

            var compiled = Load(compilation, hash, cancellationToken, out var emitDiagnostics);
            if (compiled is null)
            {
                return new ScriptCompilationResult
                {
                    Success = false,
                    Diagnostics = emitDiagnostics,
                    CodeHash = hash
                };
            }

            lock (_cacheGate)
            {
                if (_cache.TryGetValue(hash, out var existing))
                {
                    _recency.Remove(existing);
                    _recency.AddFirst(existing);
                    compiled = existing.Value.Script;
                }
                else
                {
                    var entry = new CacheEntry(hash, compiled);
                    var node = _recency.AddFirst(entry);
                    _cache.Add(hash, node);
                    if (_cache.Count > _capacity)
                    {
                        var leastRecent = _recency.Last!;
                        _recency.RemoveLast();
                        _cache.Remove(leastRecent.Value.Hash);
                    }
                }
            }

            return new ScriptCompilationResult
            {
                Success = true,
                CodeHash = hash,
                Script = compiled
            };
        }, cancellationToken);
    }

    public static async Task ExecuteAsync(ScriptCompilationResult compilation, CSharpScriptContext context, CancellationToken cancellationToken = default)
    {
        if (!compilation.Success || compilation.Script is not { } compiled)
        {
            throw new CSharpScriptException("Only a successfully compiled script can run.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await compiled.Factory([context, null]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CSharpScriptExecutionException($"Error executing C# script: {ex.Message}", ex);
        }
    }

    private static CompiledScript? Load(
        Compilation compilation, string hash, CancellationToken cancellationToken, out IReadOnlyList<Diagnostic> diagnostics)
    {
        using var image = new MemoryStream();
        var emit = compilation.Emit(image, cancellationToken: cancellationToken);
        diagnostics = emit.Diagnostics;

        if (!emit.Success)
            return emit.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) ? null : NoCode;

        var entryPoint = compilation.GetEntryPoint(cancellationToken)!;
        image.Position = 0;
        var loadContext = new AssemblyLoadContext($"script-{hash[..16]}", isCollectible: true);
        var assembly = loadContext.LoadFromStream(image);

        var factory = assembly.GetType(entryPoint.ContainingType.MetadataName, throwOnError: true)!
            .GetMethod(entryPoint.MetadataName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .CreateDelegate<Func<object?[], Task<object>>>();

        return new CompiledScript(loadContext, factory);
    }

    private static readonly CompiledScript NoCode = new(null, _ => Task.FromResult<object>(null!));

    private static readonly DiagnosticDescriptor ReferenceDirectiveRefused = new(
        "REEVESCRIPT001",
        "Assembly references are not supported",
        "#r is not supported: a script can use only the assemblies the scripting environment lists",
        "Scripting",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static IEnumerable<Diagnostic> RefusedReferenceDirectives(Compilation compilation, CancellationToken cancellationToken) =>
        compilation.SyntaxTrees
            .SelectMany(tree => tree.GetRoot(cancellationToken).DescendantNodes(descendIntoTrivia: true))
            .OfType<ReferenceDirectiveTriviaSyntax>()
            .Select(directive => Diagnostic.Create(ReferenceDirectiveRefused, directive.GetLocation()));

    private static string ComputeHash(string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);
        var hashBytes = SHA256.HashData(bytes);
        return Convert.ToHexString(hashBytes);
    }

    public void Dispose()
    {
        lock (_cacheGate)
        {
            _cache.Clear();
            _recency.Clear();
        }
    }

    private sealed class CacheEntry(string hash, CompiledScript script)
    {
        public string Hash { get; } = hash;
        public CompiledScript Script { get; } = script;
    }
}

internal sealed record CompiledScript(AssemblyLoadContext? LoadContext, Func<object?[], Task<object>> Factory);
