using System.Reflection;
using System.Text;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Scripting;

public static class CSharpScriptHostSurface
{
    public sealed record HostMember(string Name, string Signature);

    private static readonly Lazy<IReadOnlyList<HostMember>> _members =
        new(BuildMembers, LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyList<HostMember> GetMembers() => _members.Value;

    private static HostMember[] BuildMembers()
    {
        var type = typeof(IScriptHostServices);

        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var propertyAccessors = properties
            .SelectMany(p => p.GetAccessors())
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);

        var members = new List<(int Order, HostMember Member)>();

        foreach (var property in properties)
        {
            members.Add((property.MetadataToken, new HostMember(property.Name, RenderProperty(property))));
        }

        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (propertyAccessors.Contains(method.Name))
                continue;

            members.Add((method.MetadataToken, new HostMember(method.Name, RenderMethod(method))));
        }

        return members
            .OrderBy(m => m.Order)
            .Select(m => m.Member)
            .ToArray();
    }

    private static string RenderProperty(PropertyInfo property)
    {
        var nullCtx = new NullabilityInfoContext();
        var nullInfo = nullCtx.Create(property);
        return $"{RenderType(property.PropertyType, nullInfo)} {property.Name} {{ get; }}";
    }

    private static string RenderMethod(MethodInfo method)
    {
        var sb = new StringBuilder();

        var nullCtx = new NullabilityInfoContext();
        var returnNullInfo = nullCtx.Create(method.ReturnParameter);
        sb.Append(RenderType(method.ReturnType, returnNullInfo));
        sb.Append(' ');
        sb.Append(method.Name);
        sb.Append('(');

        var parameters = method.GetParameters()
            .Where(p => p.ParameterType != typeof(CancellationToken))
            .ToArray();

        for (var i = 0; i < parameters.Length; i++)
        {
            if (i > 0)
                sb.Append(", ");

            var parameter = parameters[i];
            var paramNullInfo = nullCtx.Create(parameter);
            sb.Append(RenderType(parameter.ParameterType, paramNullInfo));
            sb.Append(' ');
            sb.Append(parameter.Name);

            if (parameter.IsOptional && parameter.HasDefaultValue)
            {
                sb.Append(" = ");
                sb.Append(RenderDefaultValue(parameter.DefaultValue));
            }
        }

        sb.Append(')');
        return sb.ToString();
    }

    private static string RenderType(Type type, NullabilityInfo? nullInfo = null)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        if (underlying is not null)
            return RenderType(underlying, nullInfo?.GenericTypeArguments.ElementAtOrDefault(0)) + "?";

        if (type.IsGenericType)
            return RenderGenericType(type, nullInfo);

        if (type.IsArray)
            return RenderArrayType(type, nullInfo);

        var plain = KeywordAlias(type) ?? type.Name;

        if (nullInfo is not null && !type.IsValueType && nullInfo.ReadState == NullabilityState.Nullable)
            plain += "?";

        return plain;
    }

    private static string RenderGenericType(Type type, NullabilityInfo? nullInfo)
    {
        var name = type.Name;
        var tick = name.IndexOf('`');
        if (tick >= 0)
            name = name[..tick];

        var typeArgs = type.GetGenericArguments();
        var nullArgs = nullInfo?.GenericTypeArguments;

        var args = typeArgs.Select((t, i) =>
            RenderType(t, nullArgs is not null && i < nullArgs.Length ? nullArgs[i] : null));

        var rendered = $"{name}<{string.Join(", ", args)}>";

        if (nullInfo is not null && !type.IsValueType && nullInfo.ReadState == NullabilityState.Nullable)
            rendered += "?";

        return rendered;
    }

    private static string RenderArrayType(Type type, NullabilityInfo? nullInfo)
    {
        var elemNullInfo = nullInfo?.ElementType;
        var rendered = RenderType(type.GetElementType()!, elemNullInfo) + "[]";
        if (nullInfo is not null && nullInfo.ReadState == NullabilityState.Nullable)
            rendered += "?";
        return rendered;
    }

    private static string? KeywordAlias(Type type) => Type.GetTypeCode(type) switch
    {
        TypeCode.Boolean => "bool",
        TypeCode.Byte => "byte",
        TypeCode.SByte => "sbyte",
        TypeCode.Char => "char",
        TypeCode.Decimal => "decimal",
        TypeCode.Double => "double",
        TypeCode.Single => "float",
        TypeCode.Int16 => "short",
        TypeCode.UInt16 => "ushort",
        TypeCode.Int32 => "int",
        TypeCode.UInt32 => "uint",
        TypeCode.Int64 => "long",
        TypeCode.UInt64 => "ulong",
        TypeCode.String => "string",
        _ => type == typeof(object) ? "object" : null,
    };

    private static string RenderDefaultValue(object? value) => value switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        string s => $"\"{s}\"",
        _ => value.ToString() ?? "null",
    };
}
