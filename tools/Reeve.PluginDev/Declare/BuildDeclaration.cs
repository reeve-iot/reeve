using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginDev.Declare;

internal sealed class DeclareException(string message) : Exception(message);

internal static partial class BuildDeclaration
{
    private const int UnloadCollections = 10;
    private const string AbstractionsPackage = "Reeve.PluginAbstractions";

    [GeneratedRegex(@"^net[1-9]\d*\.0$")]
    private static partial Regex FrameworkName();

    public static PluginDeclaration Describe(string entryDllPath, string pluginTypeId, HostClosure host)
    {
        if (!File.Exists(entryDllPath))
        {
            throw new DeclareException($"The build file {entryDllPath} does not exist.");
        }

        var unprovided = BuildClosureCheck.Unprovided(entryDllPath, host);
        if (unprovided.Count > 0)
        {
            throw new DeclareException(
                $"The build needs assemblies that are neither among its files nor provided by the plugin host: {string.Join(", ", unprovided)}.");
        }

        RefuseNewerSdk(entryDllPath);
        var (descriptor, contexts, problem) = DescribeIn(entryDllPath, pluginTypeId);
        for (var collection = 0; contexts.Any(context => context.IsAlive) && collection < UnloadCollections; collection++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        if (problem is not null)
        {
            throw new DeclareException(problem);
        }

        var declaration = PluginDeclarations.Of(descriptor!);
        if (PluginDeclarationRules.Refusal(declaration) is { } refusal)
        {
            throw new DeclareException($"{NativePluginRefusals.InvalidDeclaration}: {refusal}");
        }

        PluginDeclarationReading reading;
        try
        {
            reading = PluginDeclarations.Read(JsonSerializer.SerializeToElement(PluginDeclarations.ToNode(declaration)));
        }
        catch (JsonException exception)
        {
            throw new DeclareException($"{NativePluginRefusals.InvalidDeclaration}: The build's declaration cannot be written at {MemberPath(exception.Path)}.");
        }

        if (reading.Problem is not null)
        {
            throw new DeclareException(NativePluginRefusals.InvalidDeclaration + ": " + reading.Problem);
        }

        if (declaration.Factory is { } factory
            && PluginManifestValidator.ValidateDeclared(pluginTypeId, factory) is { Count: > 0 } errors)
        {
            throw new DeclareException($"{NativePluginRefusals.InvalidDeclaration}: {errors[0]}");
        }

        return declaration;
    }

    public static PluginDeclaration Same(IReadOnlyList<(string Framework, PluginDeclaration Declaration)> builds)
    {
        if (builds.Count == 0)
        {
            throw new DeclareException("There is no build to describe.");
        }

        var first = builds[0];
        foreach (var other in builds.Skip(1))
        {
            var path = PluginDeclarations.FirstDifference(first.Declaration, other.Declaration);
            if (path is not null)
            {
                throw new DeclareException($"The builds declare different things: {first.Framework} and {other.Framework} differ at {path}.");
            }
        }

        return first.Declaration;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (PluginTypeDescriptor? Descriptor, List<WeakReference> Contexts, string? Problem) DescribeIn(string entryDllPath, string pluginTypeId)
    {
        var contexts = new List<WeakReference>();
        var logger = new RecordingLogger();
        var describer = new PluginTypeDescriber(logger)
        {
            ContextUsed = context => contexts.Add(new WeakReference(context)),
        };
        try
        {
            var ids = describer.ExportedTypeIds(entryDllPath);
            if (ids.Count > 1)
            {
                return (null, contexts, $"The assembly exports the plugin types {string.Join(", ", ids)}. A manifest declares one plugin type; build one assembly per type.");
            }

            var descriptor = describer.Describe(new DescribeTypeRequest(entryDllPath, pluginTypeId));
            if (!string.Equals(descriptor.PluginTypeId, pluginTypeId, StringComparison.Ordinal))
            {
                return (null, contexts, $"The factory reports the plugin type id '{descriptor.PluginTypeId}'; the manifest says '{pluginTypeId}'.");
            }

            if (logger.Entries.Count > 0)
            {
                return (null, contexts, "The build did not load completely: " + logger.Entries[0]);
            }

            return (descriptor, contexts, null);
        }
        catch (PoolCallException exception)
        {
            var cause = exception.InnerException is null ? string.Empty : $" {exception.InnerException.Message}";
            return (null, contexts, $"{exception.Code}: {exception.Message}{cause}");
        }
    }

    private static string MemberPath(string? jsonPath)
    {
        var segments = (jsonPath ?? string.Empty).TrimStart('$').Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(segment => char.ToLowerInvariant(segment[0]) + segment[1..]);
        return string.Join('.', segments.Prepend(PluginDeclarationSchema.Member));
    }

    private static void RefuseNewerSdk(string entryDllPath)
    {
        var depsPath = Path.ChangeExtension(entryDllPath, ".deps.json");
        if (!File.Exists(depsPath))
        {
            return;
        }

        using var deps = JsonDocument.Parse(File.ReadAllText(depsPath));
        if (!deps.RootElement.TryGetProperty("libraries", out var libraries))
        {
            return;
        }

        var prefix = AbstractionsPackage + "/";
        var library = libraries.EnumerateObject()
            .Select(entry => entry.Name)
            .FirstOrDefault(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (library is null)
        {
            return;
        }

        var sdk = library[prefix.Length..];
        var tool = typeof(IPluginFactory).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? throw new DeclareException("This reeve-plugindev carries a Reeve.PluginAbstractions without a version.");
        if (!SemVer.TryParse(sdk, out var sdkVersion) || !SemVer.TryParse(tool, out var toolVersion))
        {
            throw new DeclareException($"Cannot compare Reeve.PluginAbstractions {sdk} with {tool}.");
        }

        if (sdkVersion.CompareTo(toolVersion) > 0)
        {
            var directory = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(entryDllPath)));
            var framework = directory is not null && FrameworkName().IsMatch(directory) ? directory : "plugin";
            throw new DeclareException(
                $"The {framework} build references Reeve.PluginAbstractions {sdk}, newer than the {tool} this reeve-plugindev carries, so it cannot describe the build. Update reeve-plugindev to {sdk} or later.");
        }
    }
}
