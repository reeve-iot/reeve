using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Reeve.PluginAbstractions;

namespace Reeve.Api.E2E;

public sealed partial record E2EStubPlugin(string PluginTypeId, string Version, string DisplayName, string Description)
{
    public const PluginCategory Category = PluginCategory.Output;
    public const string EntryAssetName = "HelloWorldPlugin.dll";

    private const string AssemblyName = "Reeve.E2E.StubPlugin";
    private const int TimestampOffset = 4;
    private const int TimestampLength = 4;
    private const int ModuleVersionIdLength = 16;

    private const MethodAttributes Implementation =
        MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot;

    public string Sha256Hex => Convert.ToHexStringLower(SHA256.HashData(Build()));

    public string AssetUrl(string slug) => QueryHelpers.AddQueryString(
        $"https://github.com/{slug}/releases/download/v{Version}/{EntryAssetName}",
        new Dictionary<string, string?>
        {
            [nameof(PluginTypeId)] = PluginTypeId,
            [nameof(DisplayName)] = DisplayName,
            [nameof(Description)] = Description,
        });

    public static E2EStubPlugin? FromAssetUrl(Uri url)
    {
        if (AssetUrlPattern.Match(url.GetLeftPart(UriPartial.Path)) is not { Success: true } asset)
            return null;

        var identity = QueryHelpers.ParseQuery(url.Query);
        return identity.TryGetValue(nameof(PluginTypeId), out var pluginTypeId)
            && identity.TryGetValue(nameof(DisplayName), out var displayName)
            && identity.TryGetValue(nameof(Description), out var description)
                ? new E2EStubPlugin(pluginTypeId.ToString(), asset.Groups["version"].Value, displayName.ToString(), description.ToString())
                : null;
    }

    public byte[] Build()
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(AssemblyName), typeof(object).Assembly);
        assembly.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(AssemblyInformationalVersionAttribute).GetConstructor([typeof(string)])!, [Version]));
        var module = assembly.DefineDynamicModule($"{AssemblyName}.dll");
        DefineFactory(module, DefinePlugin(module));

        using var stream = new MemoryStream();
        assembly.Save(stream);
        return WithReproducibleIdentity(stream.ToArray());
    }

    private static ConstructorBuilder DefinePlugin(ModuleBuilder module)
    {
        var plugin = module.DefineType("StubPlugin", TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), [typeof(IReevePlugin)]);
        var completed = typeof(Task).GetProperty(nameof(Task.CompletedTask))!.GetMethod!;
        Implement(plugin, typeof(IReevePlugin), nameof(IReevePlugin.StartAsync), il => il.Emit(OpCodes.Call, completed));
        Implement(plugin, typeof(IReevePlugin), nameof(IReevePlugin.StopAsync), il => il.Emit(OpCodes.Call, completed));
        Implement(plugin, typeof(IAsyncDisposable), nameof(IAsyncDisposable.DisposeAsync), il =>
            il.Emit(OpCodes.Call, typeof(ValueTask).GetProperty(nameof(ValueTask.CompletedTask))!.GetMethod!));
        Implement(plugin, typeof(IReevePlugin), nameof(IReevePlugin.GetHealth), il =>
        {
            il.Emit(OpCodes.Ldc_I4, (int)PluginHealthStatus.Healthy);
            il.Emit(OpCodes.Ldstr, "The stub plugin is running.");
            il.Emit(OpCodes.Call, typeof(DateTimeOffset).GetProperty(nameof(DateTimeOffset.UtcNow))!.GetMethod!);
            il.Emit(OpCodes.Newobj, typeof(PluginHealthReport).GetConstructor([typeof(PluginHealthStatus), typeof(string), typeof(DateTimeOffset)])!);
        });
        var constructor = plugin.DefineDefaultConstructor(MethodAttributes.Public);
        plugin.CreateType();
        return constructor;
    }

    private void DefineFactory(ModuleBuilder module, ConstructorBuilder plugin)
    {
        var factory = module.DefineType("StubPluginFactory", TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), [typeof(IPluginFactory), typeof(IPluginRegistration)]);
        Implement(factory, typeof(IPluginFactory), $"get_{nameof(IPluginFactory.PluginTypeId)}", il => il.Emit(OpCodes.Ldstr, PluginTypeId));
        Implement(factory, typeof(IPluginFactory), $"get_{nameof(IPluginFactory.DisplayName)}", il => il.Emit(OpCodes.Ldstr, DisplayName));
        Implement(factory, typeof(IPluginFactory), $"get_{nameof(IPluginFactory.Description)}", il => il.Emit(OpCodes.Ldstr, Description));
        Implement(factory, typeof(IPluginFactory), $"get_{nameof(IPluginFactory.Category)}", il => il.Emit(OpCodes.Ldc_I4, (int)Category));
        Implement(factory, typeof(IPluginFactory), $"get_{nameof(IPluginFactory.ConfigurationSchema)}", il =>
        {
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Newarr, typeof(PluginConfigField));
        });
        Implement(factory, typeof(IPluginFactory), nameof(IPluginFactory.Create), il => il.Emit(OpCodes.Newobj, plugin));
        Implement(factory, typeof(IPluginRegistration), nameof(IPluginRegistration.GetPluginFactories), il =>
        {
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Newarr, typeof(IPluginFactory));
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Stelem_Ref);
        });
        factory.DefineDefaultConstructor(MethodAttributes.Public);
        factory.CreateType();
    }

    private static void Implement(TypeBuilder type, Type contract, string name, Action<ILGenerator> pushResult)
    {
        var member = contract.GetMethod(name)!;
        var method = type.DefineMethod(name, Implementation, member.ReturnType, [.. member.GetParameters().Select(parameter => parameter.ParameterType)]);
        var il = method.GetILGenerator();
        pushResult(il);
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(method, member);
    }

    private static byte[] WithReproducibleIdentity(byte[] image)
    {
        using var reader = new PEReader(new MemoryStream(image, writable: false));
        var metadata = reader.GetMetadataReader();
        var generatedId = metadata.GetGuid(metadata.GetModuleDefinition().Mvid).ToByteArray();
        var moduleVersionId = image.AsSpan(image.AsSpan().IndexOf(generatedId), ModuleVersionIdLength);
        moduleVersionId.Clear();
        image.AsSpan(reader.PEHeaders.CoffHeaderStartOffset + TimestampOffset, TimestampLength).Clear();
        SHA256.HashData(image).AsSpan(0, ModuleVersionIdLength).CopyTo(moduleVersionId);
        return image;
    }

    [GeneratedRegex(@"^https://github\.com/[^/]+/[^/]+/releases/download/v(?<version>[^/]+)/[^/]+\.dll$", RegexOptions.IgnoreCase, "en-US")]
    private static partial Regex AssetUrlPattern { get; }
}
