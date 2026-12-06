using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins.Validation;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Validation;

public sealed class PluginPreflightValidator(
    ILogger<PluginPreflightValidator> logger,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime) : IPluginPreflightValidator
{
    public Task<PreflightValidationResult> ValidateAsync(
        string assemblyPath,
        PreflightManifest manifest,
        string hostVersion,
        CancellationToken ct)
    {
        if (!File.Exists(assemblyPath))
        {
            return Task.FromResult<PreflightValidationResult>(
                new PreflightValidationResult.Failure(
                    new PreflightValidationFailure(
                        PreflightValidationFailure.Codes.AssemblyMissing,
                        new[] { $"Plugin assembly not found at '{assemblyPath}'." })));
        }

        if (Reeve.Application.Versioning.PluginEntryResolver.CheckFramework(assemblyPath, hostRuntime.Major)
            is Reeve.Application.Versioning.PluginEntry.Refused refusal)
        {
            return Task.FromResult<PreflightValidationResult>(
                new PreflightValidationResult.Failure(
                    new PreflightValidationFailure(
                        "target_framework_unsupported",
                        new[] { $"Plugin requires .NET {refusal.RequiredRuntimeMajor}; this host runs on .NET {hostRuntime.Major}." })));
        }

        try
        {
            return Task.FromResult(Validate(assemblyPath, manifest, hostVersion));
        }
        catch (BadImageFormatException ex)
        {
            logger.LogWarning(ex, "Pre-flight: assembly '{Path}' is not a valid managed PE.", assemblyPath);
            return Task.FromResult<PreflightValidationResult>(
                new PreflightValidationResult.Failure(
                    new PreflightValidationFailure(
                        PreflightValidationFailure.Codes.AssemblyUnreadable,
                        new[] { $"Assembly '{Path.GetFileName(assemblyPath)}' is not a valid managed PE." })));
        }
        catch (Exception ex) when (PluginInstanceManager.IsReadFailure(ex))
        {
            logger.LogWarning(ex, "Pre-flight: could not open assembly '{Path}' or a file it needs.", assemblyPath);
            return Task.FromResult<PreflightValidationResult>(
                new PreflightValidationResult.Failure(
                    new PreflightValidationFailure(
                        PreflightValidationFailure.Codes.AssemblyMissing,
                        new[] { $"Could not open '{Path.GetFileName(assemblyPath)}' or a file it needs: {ex.GetType().Name}." })));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Pre-flight: unexpected error reading assembly '{Path}'.", assemblyPath);
            return Task.FromResult<PreflightValidationResult>(
                new PreflightValidationResult.Failure(
                    new PreflightValidationFailure(
                        PreflightValidationFailure.Codes.AssemblyUnreadable,
                        new[] { $"Could not inspect '{Path.GetFileName(assemblyPath)}': {ex.GetType().Name}." })));
        }
    }

    private PreflightValidationResult Validate(string assemblyPath, PreflightManifest manifest, string hostVersion)
    {
        var shared = new HashSet<string>(PluginLoadContext.SharedAssemblies, StringComparer.OrdinalIgnoreCase);
        var trusted = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        var hostFiles = string.IsNullOrEmpty(trusted)
            ? Directory.GetFiles(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "*.dll")
            : trusted.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        var runtimeAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hostSharedVersions = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);

        var candidateDir = Path.GetDirectoryName(assemblyPath) ?? "";
        if (Directory.Exists(candidateDir))
        {
            foreach (var dll in Directory.GetFiles(candidateDir, "*.dll"))
            {
                if (!shared.Contains(Path.GetFileNameWithoutExtension(dll)) && runtimeAssemblies.Add(dll))
                {
                    present.Add(Path.GetFileName(dll));
                }
            }
        }

        foreach (var dll in hostFiles)
        {
            var name = Path.GetFileNameWithoutExtension(dll);
            if (shared.Contains(name))
            {
                runtimeAssemblies.Add(dll);
                hostSharedVersions[name] = AssemblyName.GetAssemblyName(dll).Version ?? new Version(0, 0);
            }
            else if (present.Add(Path.GetFileName(dll)))
            {
                runtimeAssemblies.Add(dll);
            }
        }

        var resolver = new PathAssemblyResolver(runtimeAssemblies);
        using var mlc = new System.Reflection.MetadataLoadContext(resolver);

        var candidate = mlc.LoadFromAssemblyPath(assemblyPath);
        var tooNew = candidate.GetReferencedAssemblies()
            .Where(r => r.Name is not null && hostSharedVersions.TryGetValue(r.Name, out var hostVersionOfShared)
                && r.Version is not null && r.Version > hostVersionOfShared)
            .Select(r => $"The plugin references {r.Name} {r.Version}; the host provides {hostSharedVersions[r.Name!]}.")
            .ToList();
        if (tooNew.Count > 0)
        {
            return new PreflightValidationResult.Failure(
                new PreflightValidationFailure(PreflightValidationFailure.Codes.AssemblyMissing, tooNew));
        }

        var missingHostTypes = MissingHostSharedTypes(assemblyPath, mlc, hostSharedVersions.Keys);
        if (missingHostTypes.Count > 0)
        {
            return new PreflightValidationResult.Failure(
                new PreflightValidationFailure(PreflightValidationFailure.Codes.HostTypeMissing,
                    missingHostTypes.Select(t => $"The plugin uses {t}, which this host does not provide; install a release built for this host.").ToList()));
        }

        Type? pluginFactoryInterface = ResolveTypeFromMlc(mlc, typeof(IPluginFactory));
        if (pluginFactoryInterface is null)
        {
            return new PreflightValidationResult.Failure(
                new PreflightValidationFailure(
                    PreflightValidationFailure.Codes.FactoryMissing,
                    FactoryUnresolvedDetails));
        }

        var factoryTypes = candidate.GetTypes()
            .Where(t => !t.IsInterface && !t.IsAbstract && pluginFactoryInterface.IsAssignableFrom(t))
            .ToList();

        if (factoryTypes.Count == 0)
        {
            return manifest.AcceptsBootOnlyParts && ExportsBootOnlyParts(mlc, candidate)
                ? CheckMinBackendVersion(manifest, hostVersion)
                : new PreflightValidationResult.Failure(
                    new PreflightValidationFailure(
                        PreflightValidationFailure.Codes.FactoryMissing,
                        new[] { $"Assembly '{Path.GetFileName(assemblyPath)}' exports no IPluginFactory implementation and no workflow block, trigger or alert subscriber registration." }));
        }
        if (factoryTypes.Count > 1)
        {
            return new PreflightValidationResult.Failure(
                new PreflightValidationFailure(
                    PreflightValidationFailure.Codes.FactoryDuplicate,
                    new[] { $"Assembly '{Path.GetFileName(assemblyPath)}' exports {factoryTypes.Count} IPluginFactory implementations; the host accepts exactly one." }));
        }

        var factoryType = factoryTypes[0];

        var pluginTypeIdProp = factoryType.GetProperty("PluginTypeId", BindingFlags.Public | BindingFlags.Instance);
        var manifestId = manifest.PluginTypeId;
        var declaredId = pluginTypeIdProp is null ? null : TryReadLiteralStringFromProperty(pluginTypeIdProp);
        if (declaredId is null)
        {
            logger.LogInformation(
                "Pre-flight: PluginTypeId of factory '{Factory}' is not a plain string literal, so it was not compared with the manifest id '{ManifestId}'; the start-time check still refuses a mismatch.",
                factoryType.FullName, manifestId);
        }
        else if (!string.Equals(declaredId, manifestId, StringComparison.OrdinalIgnoreCase))
        {
            return new PreflightValidationResult.Failure(
                new PreflightValidationFailure(
                    PreflightValidationFailure.Codes.TypeMismatch,
                    new[]
                    {
                        $"Factory '{factoryType.FullName}' declares PluginTypeId='{declaredId}' but the manifest declares pluginTypeId='{manifestId}'.",
                    }));
        }

        var createMethod = factoryType.GetMethod("Create", BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            types: new[]
            {
                ResolveTypeFromMlc(mlc, typeof(Guid))!,
                ResolveTypeFromMlc(mlc, typeof(IReadOnlyDictionary<string, string>))!,
                ResolveTypeFromMlc(mlc, typeof(IPluginHostServices))!,
            },
            modifiers: null);
        if (createMethod is not null)
        {
            var returnType = createMethod.ReturnType;
            var implemented = returnType.GetInterfaces().Select(i => MapInterfaceToCapability(i.FullName)).Where(c => c is not null).ToHashSet(StringComparer.OrdinalIgnoreCase)!;
            if (implemented.Count > 0)
            {
                var declared = manifest.Capabilities.Select(c => c.ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var missing = declared.Except(implemented, StringComparer.OrdinalIgnoreCase).ToList();
                if (missing.Count > 0)
                {
                    return new PreflightValidationResult.Failure(
                        new PreflightValidationFailure(
                            PreflightValidationFailure.Codes.CapabilityMismatch,
                            missing.Select(c => $"Manifest declares capability '{c}' but the factory's plugin type does not implement it.").ToList()));
                }
            }
        }

        return CheckMinBackendVersion(manifest, hostVersion);
    }

    private static List<string> MissingHostSharedTypes(
        string assemblyPath, System.Reflection.MetadataLoadContext mlc, IEnumerable<string> hostShared)
    {
        var shared = new HashSet<string>(hostShared, StringComparer.OrdinalIgnoreCase);
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var handle in reader.TypeReferences)
        {
            var reference = reader.GetTypeReference(handle);
            if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference)
                continue;
            var assemblyName = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name);
            if (!shared.Contains(assemblyName))
                continue;
            var ns = reader.GetString(reference.Namespace);
            var fullName = ns.Length == 0 ? reader.GetString(reference.Name) : $"{ns}.{reader.GetString(reference.Name)}";
            if (mlc.LoadFromAssemblyName(assemblyName).GetType(fullName, throwOnError: false) is null)
                missing.Add($"{fullName} ({assemblyName})");
        }

        return missing.ToList();
    }

    private static readonly Type[] BootOnlyPartInterfaces =
    [
        typeof(IWorkflowBlockRegistration),
        typeof(ITriggerPluginRegistration),
        typeof(ISystemAlertSubscriber),
    ];
    private static readonly string[] FactoryUnresolvedDetails = new[] { "The candidate assembly cannot resolve Reeve.PluginAbstractions.IPluginFactory in its dependency graph." };

    private static bool ExportsBootOnlyParts(System.Reflection.MetadataLoadContext mlc, Assembly candidate)
    {
        var parts = BootOnlyPartInterfaces
            .Select(part => ResolveTypeFromMlc(mlc, part))
            .OfType<Type>()
            .ToList();
        return candidate.GetTypes().Any(t => !t.IsInterface && !t.IsAbstract && parts.Any(part => part.IsAssignableFrom(t)));
    }

    private PreflightValidationResult CheckMinBackendVersion(PreflightManifest manifest, string hostVersion)
    {
        if (!string.IsNullOrWhiteSpace(manifest.MinBackendVersion))
        {
            if (!Reeve.Application.Versioning.SemVer.TryParse(manifest.MinBackendVersion, out var min))
            {
                return new PreflightValidationResult.Failure(
                    new PreflightValidationFailure(
                        PreflightValidationFailure.Codes.MinBackendVersionFail,
                        new[] { $"Manifest minBackendVersion '{manifest.MinBackendVersion}' is not a valid version." }));
            }

            if (!Reeve.Application.Versioning.SemVer.TryParse(hostVersion, out var actual))
            {
                logger.LogDebug(
                    "Pre-flight: could not parse hostVersion '{Host}' as semver; skipping the minBackendVersion check.",
                    hostVersion);
            }
            else if (actual < min)
            {
                return new PreflightValidationResult.Failure(
                    new PreflightValidationFailure(
                        PreflightValidationFailure.Codes.MinBackendVersionFail,
                        new[] { $"Manifest requires backend >= {manifest.MinBackendVersion}; running host is {hostVersion}." }));
            }
        }

        return PreflightValidationResult.Success.Instance;
    }

    internal static string? MapInterfaceToCapability(string? interfaceFullName)
    {
        return interfaceFullName switch
        {
            "Reeve.PluginAbstractions.IInputPlugin" => "input",
            "Reeve.PluginAbstractions.IOutputPlugin" => "output",
            "Reeve.PluginAbstractions.INotificationSink" => "notification",
            _ => null,
        };
    }

    private static Type? ResolveTypeFromMlc(System.Reflection.MetadataLoadContext mlc, Type hostType)
    {
        var asmName = hostType.Assembly.GetName().Name;
        if (string.IsNullOrEmpty(asmName)) return null;
        try
        {
            var mlcAsm = mlc.LoadFromAssemblyName(asmName);
            return mlcAsm.GetType(hostType.FullName!);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static string? TryReadLiteralStringFromProperty(PropertyInfo property)
    {
        var getter = property.GetMethod;
        var il = getter?.GetMethodBody()?.GetILAsByteArray();
        if (getter is null || il is null || MatchLiteralStringGetter(il) is not { } token)
        {
            return null;
        }

        var path = getter.Module.FullyQualifiedName;
        if (string.IsNullOrEmpty(path))
        {
            throw new InvalidOperationException($"The module declaring '{getter.DeclaringType?.FullName}' has no module file to read its strings from.");
        }

        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        return pe.GetMetadataReader().GetUserString(MetadataTokens.UserStringHandle(token & 0x00FFFFFF));
    }

    private static int? MatchLiteralStringGetter(ReadOnlySpan<byte> il)
    {
        const byte Nop = 0x00, Ldloc0 = 0x06, Stloc0 = 0x0A, Ldstr = 0x72, BrS = 0x2B, Ret = 0x2A;

        var i = SkipNops(il, 0);
        if (i + 5 > il.Length || il[i] != Ldstr)
        {
            return null;
        }

        var token = BinaryPrimitives.ReadInt32LittleEndian(il.Slice(i + 1, 4));
        if ((token & unchecked((int)0xFF000000)) != 0x70000000)
        {
            throw new BadImageFormatException("A ldstr operand is not a user-string token.");
        }

        i = SkipNops(il, i + 5);
        if (i < il.Length && il[i] == Stloc0)
        {
            i = SkipNops(il, i + 1);
            if (i + 1 >= il.Length || il[i] != BrS || il[i + 1] != Nop)
            {
                return null;
            }

            i = SkipNops(il, i + 2);
            if (i >= il.Length || il[i] != Ldloc0)
            {
                return null;
            }

            i = SkipNops(il, i + 1);
        }

        return i == il.Length - 1 && il[i] == Ret ? token : null;

        static int SkipNops(ReadOnlySpan<byte> code, int at)
        {
            while (at < code.Length && code[at] == Nop)
            {
                at++;
            }

            return at;
        }
    }
}
