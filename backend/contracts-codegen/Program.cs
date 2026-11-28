using Reeve.ContractsCodegen;
using Reeve.ContractsCodegen.Zod;

if (args.Length == 0)
{
    PrintUsage();
    return 2;
}

string repoRoot = FindRepoRoot();
var catalog = CanonicalModel.BuildCatalog();

IReadOnlyList<GeneratedFile> zod;
try
{
    zod = ZodGenerator.Generate(ContractAreas.All());
}
catch (ContractsCodegenException ex)
{
    Console.Error.WriteLine($"FAIL: {ex.Message}");
    return 1;
}

var artifacts = new (string RelativePath, string Content)[]
{
    (BackendEmitter.GeneratedRelativePath, BackendEmitter.Emit(catalog)),
    (FrontendEmitter.GeneratedRelativePath, FrontendEmitter.Emit(catalog)),
}.Concat(zod.Select(file => (file.RelativePath, file.Content))).ToArray();

switch (args[0])
{
    case "generate":
        return RunGenerate(repoRoot, artifacts);
    case "check":
        return RunCheck(repoRoot, artifacts);
    default:
        PrintUsage();
        return 2;
}

static void PrintUsage()
{
    Console.Error.WriteLine("Usage: dotnet run --project backend/contracts-codegen -- <generate|check>");
    Console.Error.WriteLine("  generate  Write the canonical catalog, canonicalDevices.ts and the generated zod modules.");
    Console.Error.WriteLine("  check     Regenerate in memory and diff against the committed files. Exit 0 if clean, 1 on drift.");
}

static int RunGenerate(string repoRoot, (string RelativePath, string Content)[] artifacts)
{
    var generatedDir = Path.Combine(repoRoot, ZodGenerator.OutputDirectory.Replace('/', Path.DirectorySeparatorChar));
    if (Directory.Exists(generatedDir))
    {
        Directory.Delete(generatedDir, recursive: true);
    }

    foreach (var (relativePath, content) in artifacts)
    {
        var abs = Path.Combine(repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        File.WriteAllText(abs, content);
        Console.WriteLine($"WROTE: {relativePath} ({content.Length} bytes)");
    }

    return 0;
}

static int RunCheck(string repoRoot, (string RelativePath, string Content)[] artifacts)
{
    int driftCount = 0;
    foreach (var (relativePath, content) in artifacts)
    {
        var abs = Path.Combine(repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(abs))
        {
            Console.WriteLine($"DRIFT: {relativePath}: generated file missing (run generate)");
            driftCount++;
            continue;
        }

        var onDisk = File.ReadAllText(abs);
        if (!string.Equals(NormalizeNewlines(onDisk), NormalizeNewlines(content), StringComparison.Ordinal))
        {
            Console.WriteLine($"DRIFT: {relativePath}: committed file does not match the C# contracts (run generate)");
            driftCount++;
        }
    }

    var expected = artifacts.Select(artifact => artifact.RelativePath).ToHashSet(StringComparer.Ordinal);
    var generatedDir = Path.Combine(repoRoot, ZodGenerator.OutputDirectory.Replace('/', Path.DirectorySeparatorChar));
    IEnumerable<string> stale = Directory.Exists(generatedDir)
        ? Directory.EnumerateFiles(generatedDir).Select(path => Path.GetRelativePath(repoRoot, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(path => !expected.Contains(path)).Order(StringComparer.Ordinal)
        : [];
    foreach (var path in stale)
    {
        Console.WriteLine($"DRIFT: {path}: no area generates this file (run generate)");
        driftCount++;
    }

    if (driftCount == 0)
    {
        Console.WriteLine($"OK: no drift across {artifacts.Length} generated artifacts.");
        return 0;
    }

    Console.Error.WriteLine($"FAIL: {driftCount} drift(s) detected. Run `dotnet run --project backend/contracts-codegen -- generate` and commit.");
    return 1;
}

static string NormalizeNewlines(string text) => text.Replace("\r\n", "\n");

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "Reeve.slnx")))
        {
            return dir.FullName;
        }

        dir = dir.Parent;
    }

    var cwd = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (cwd is not null)
    {
        if (File.Exists(Path.Combine(cwd.FullName, "Reeve.slnx")))
        {
            return cwd.FullName;
        }

        cwd = cwd.Parent;
    }

    throw new InvalidOperationException("Could not locate repository root (Reeve.slnx not found).");
}
