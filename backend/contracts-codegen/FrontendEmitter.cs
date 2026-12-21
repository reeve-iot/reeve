using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.ContractsCodegen;

internal static class FrontendEmitter
{
    public const string GeneratedRelativePath = "frontend/src/contracts/generated/canonicalDevices.ts";

    public static string Emit(IReadOnlyList<DeviceCatalog> catalog)
    {
        var sb = new StringBuilder();
        EmitBanner(sb);
        EmitImports(sb);
        EmitCapabilityKind(sb);
        EmitTokenUnions(sb);
        EmitLeafSchemas(sb);
        EmitDeviceSchemas(sb, catalog);
        EmitCatalog(sb, catalog);
        return sb.ToString();
    }

    private static void EmitBanner(StringBuilder sb)
    {
        sb.Append("// AUTO-GENERATED from Reeve.Contracts.Devices.Canonical. DO NOT EDIT BY HAND.\n");
        sb.Append("// Regenerate: dotnet run --project backend/contracts-codegen -- generate\n");
        sb.Append('\n');
    }

    private static void EmitImports(StringBuilder sb)
    {
        sb.Append("import { z } from 'zod'\n");
        sb.Append("import { guidSchema, isoDateTimeSchema } from '../primitives'\n");
        sb.Append('\n');
    }

    private static void EmitCapabilityKind(StringBuilder sb)
    {
        var names = Enum.GetNames<CapabilityKind>();
        sb.Append("export const capabilityKindSchema = z.enum([");
        sb.Append(string.Join(", ", names.Select(n => $"'{n}'")));
        sb.Append("])\n");
        sb.Append("export type CapabilityKind = z.infer<typeof capabilityKindSchema>\n");
        sb.Append('\n');
        sb.Append("export const capabilityRoleSchema = z.enum([");
        sb.Append(string.Join(", ", Enum.GetNames<CapabilityRole>().Select(n => $"'{n}'")));
        sb.Append("])\n");
        sb.Append("export type CapabilityRole = z.infer<typeof capabilityRoleSchema>\n");
        sb.Append('\n');
    }

    private static void EmitTokenUnions(StringBuilder sb)
    {
        foreach (var tokensType in TokenClasses())
        {
            var tokens = CanonicalModel.ReadAllTokens(tokensType);
            var schemaVar = TokenSchemaVar(tokensType);
            sb.Append($"export const {schemaVar} = z.enum([");
            sb.Append(string.Join(", ", tokens.Select(t => $"'{t}'")));
            sb.Append("])\n");
            sb.Append($"export type {TokenTypeName(tokensType)} = z.infer<typeof {schemaVar}>\n");
            sb.Append('\n');
        }
    }

    private static void EmitLeafSchemas(StringBuilder sb)
    {
        EmitEnum<ColorModel>(sb, "colorModel", "ColorModel");

        sb.Append("export const colorValueSchema = z.object({\n");
        sb.Append("  red: z.number(),\n");
        sb.Append("  green: z.number(),\n");
        sb.Append("  blue: z.number(),\n");
        sb.Append("  model: colorModelSchema,\n");
        sb.Append("  hue: z.number().nullable().optional(),\n");
        sb.Append("  saturation: z.number().nullable().optional(),\n");
        sb.Append("  x: z.number().nullable().optional(),\n");
        sb.Append("  y: z.number().nullable().optional(),\n");
        sb.Append("}).passthrough()\n");
        sb.Append("export type ColorValue = z.infer<typeof colorValueSchema>\n");
        sb.Append('\n');

        sb.Append("export const powerSpecSchema = z.object({\n");
        sb.Append("  power: z.number().nullable().optional(),\n");
        sb.Append("  energy: z.number().nullable().optional(),\n");
        sb.Append("  voltage: z.number().nullable().optional(),\n");
        sb.Append("  current: z.number().nullable().optional(),\n");
        sb.Append("}).passthrough()\n");
        sb.Append("export type PowerSpec = z.infer<typeof powerSpecSchema>\n");
        sb.Append('\n');

        sb.Append("export const switchChannelSchema = z.object({\n");
        sb.Append("  index: z.number(),\n");
        sb.Append("  isOn: z.boolean(),\n");
        sb.Append("  label: z.string().nullable().optional(),\n");
        sb.Append("}).passthrough()\n");
        sb.Append("export type SwitchChannel = z.infer<typeof switchChannelSchema>\n");
        sb.Append('\n');

        sb.Append("export const outletChannelSchema = z.object({\n");
        sb.Append("  index: z.number(),\n");
        sb.Append("  isOn: z.boolean(),\n");
        sb.Append("  power: powerSpecSchema.nullable().optional(),\n");
        sb.Append("  label: z.string().nullable().optional(),\n");
        sb.Append("  brightness: z.number().nullable().optional(),\n");
        sb.Append("}).passthrough()\n");
        sb.Append("export type OutletChannel = z.infer<typeof outletChannelSchema>\n");
        sb.Append('\n');

        sb.Append("export const applianceChannelSchema = z.object({\n");
        sb.Append("  index: z.number(),\n");
        sb.Append("  label: z.string().nullable().optional(),\n");
        sb.Append("  targetTemperature: z.number().nullable().optional(),\n");
        sb.Append("  currentTemperature: z.number().nullable().optional(),\n");
        sb.Append("  temperatureLevel: z.string().nullable().optional(),\n");
        sb.Append("  isOn: z.boolean().nullable().optional(),\n");
        sb.Append("}).passthrough()\n");
        sb.Append("export type ApplianceChannel = z.infer<typeof applianceChannelSchema>\n");
        sb.Append('\n');

        sb.Append("export const buttonChannelSchema = z.object({\n");
        sb.Append("  index: z.number(),\n");
        sb.Append("  label: z.string().nullable().optional(),\n");
        sb.Append("}).passthrough()\n");
        sb.Append("export type ButtonChannel = z.infer<typeof buttonChannelSchema>\n");
        sb.Append('\n');

        EmitEnum<UnmappedPropertyValueType>(sb, "unmappedPropertyValueType", "UnmappedPropertyValueType");
        sb.Append("export const canonicalUnmappedPropertySchema = z.object({\n");
        sb.Append("  key: z.string(),\n");
        sb.Append("  valueType: unmappedPropertyValueTypeSchema,\n");
        sb.Append("  currentValue: z.string().nullable(),\n");
        sb.Append("  displayName: z.string().nullable().optional(),\n");
        sb.Append("  allowedValues: z.array(z.string()).nullable().optional(),\n");
        sb.Append("  writable: z.boolean(),\n");
        sb.Append("  unit: z.string().nullable().optional(),\n");
        sb.Append("  description: z.string().nullable().optional(),\n");
        sb.Append("}).passthrough()\n");
        sb.Append("export type CanonicalUnmappedProperty = z.infer<typeof canonicalUnmappedPropertySchema>\n");
        sb.Append('\n');
    }

    private static void EmitEnum<T>(StringBuilder sb, string camelName, string typeName) where T : struct, Enum
    {
        var schemaVar = $"{camelName}Schema";
        if (SerialisesAsString<T>())
        {
            sb.Append($"export const {schemaVar} = z.enum([");
            sb.Append(string.Join(", ", Enum.GetNames<T>().Select(n => $"'{n}'")));
            sb.Append("])\n");
            sb.Append($"export type {typeName} = z.infer<typeof {schemaVar}>\n");
            sb.Append('\n');
            return;
        }

        sb.Append($"export const {typeName} = {{\n");
        foreach (var name in Enum.GetNames<T>())
        {
            var ordinal = Convert.ToInt64(Enum.Parse<T>(name), System.Globalization.CultureInfo.InvariantCulture);
            sb.Append($"  {name}: {ordinal},\n");
        }

        sb.Append("} as const\n");
        sb.Append($"export type {typeName} = (typeof {typeName})[keyof typeof {typeName}]\n");
        sb.Append($"export const {schemaVar} = z.nativeEnum({typeName})\n");
        sb.Append('\n');
    }

    private static bool SerialisesAsString<T>() where T : struct, Enum
    {
        var attr = typeof(T).GetCustomAttribute<JsonConverterAttribute>(inherit: false);
        var converterType = attr?.ConverterType;
        if (converterType is null)
        {
            return false;
        }

        if (converterType == typeof(JsonStringEnumConverter))
        {
            return true;
        }

        return converterType.IsGenericType
            && converterType.GetGenericTypeDefinition() == typeof(JsonStringEnumConverter<>);
    }

    private static void EmitDeviceSchemas(StringBuilder sb, IReadOnlyList<DeviceCatalog> catalog)
    {
        foreach (var device in catalog)
        {
            var typeName = device.DeviceType.ToString();
            var schemaVar = $"{CanonicalModel.CamelCase(typeName)}DeviceSchema";
            sb.Append($"export const {schemaVar} = z.object({{\n");

            sb.Append("  id: guidSchema,\n");
            sb.Append("  sourceId: z.string(),\n");
            sb.Append("  friendlyName: z.string(),\n");
            sb.Append($"  type: z.literal('{typeName}'),\n");
            sb.Append("  online: z.boolean(),\n");
            sb.Append("  lastUpdateUtc: isoDateTimeSchema.nullable(),\n");

            foreach (var member in CanonicalModel.EnumerateCapabilityMembers(device.RecordType))
            {
                var field = CanonicalModel.CamelCase(member.Name);
                sb.Append($"  {field}: {ZodFor(member)},\n");
            }

            sb.Append("  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),\n");
            sb.Append("}).passthrough()\n");
            sb.Append($"export type {typeName}Device = z.infer<typeof {schemaVar}>\n");
            sb.Append('\n');
        }
    }

    private static string ZodFor(PropertyInfo member)
    {
        var isNullable = !member.PropertyType.IsValueType
            || Nullable.GetUnderlyingType(member.PropertyType) is not null;
        var underlying = Nullable.GetUnderlyingType(member.PropertyType) ?? member.PropertyType;
        string baseExpr;

        if (underlying.IsGenericType && underlying.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
        {
            var element = underlying.GetGenericArguments()[0];
            baseExpr = element == typeof(string)
                ? "z.array(z.string())"
                : $"z.array({CanonicalModel.CamelCase(element.Name)}Schema)";
        }
        else if (underlying == typeof(ColorValue))
        {
            baseExpr = "colorValueSchema";
        }
        else if (underlying == typeof(PowerSpec))
        {
            baseExpr = "powerSpecSchema";
        }
        else if (underlying == typeof(bool))
        {
            baseExpr = "z.boolean()";
        }
        else if (underlying == typeof(string) && member.GetCustomAttribute<CanonicalEnumAttribute>(false) is { } enumAttr)
        {
            baseExpr = TokenSchemaVar(enumAttr.TokensType);
        }
        else if (underlying == typeof(string))
        {
            baseExpr = "z.string()";
        }
        else
        {
            baseExpr = "z.number()";
        }

        return isNullable ? $"{baseExpr}.nullable().optional()" : baseExpr;
    }

    private static void EmitCatalog(StringBuilder sb, IReadOnlyList<DeviceCatalog> catalog)
    {
        sb.Append("export interface CanonicalCapabilityDescriptor {\n");
        sb.Append("  key: string\n");
        sb.Append("  kind: CapabilityKind\n");
        sb.Append("  label: string\n");
        sb.Append("  unit?: string\n");
        sb.Append("  min?: number\n");
        sb.Append("  max?: number\n");
        sb.Append("  step?: number\n");
        sb.Append("  allowedTokens?: readonly string[]\n");
        sb.Append("  role?: CapabilityRole\n");
        sb.Append("  isCommand?: boolean\n");
        sb.Append("  restingTokens?: readonly string[]\n");
        sb.Append("  supersededBy?: string\n");
        sb.Append("}\n");
        sb.Append('\n');
        sb.Append("export const canonicalCapabilityCatalog = {\n");
        foreach (var device in catalog)
        {
            var typeName = device.DeviceType.ToString();
            sb.Append($"  {typeName}: [\n");
            foreach (var d in device.Descriptors)
            {
                sb.Append("    ");
                sb.Append(EmitTsDescriptor(d));
                sb.Append(",\n");
            }

            sb.Append("  ],\n");
        }

        sb.Append("} as const satisfies Record<string, readonly CanonicalCapabilityDescriptor[]>\n");
        sb.Append('\n');
        sb.Append("export type CanonicalDeviceTypeKey = keyof typeof canonicalCapabilityCatalog\n");
        sb.Append('\n');
        sb.Append("export const canonicalChannelMembers = {\n");
        foreach (var (deviceType, members) in Reeve.Contracts.Devices.Canonical.Generated.CanonicalCapabilityCatalog.ChannelMembers.OrderBy(entry => entry.Key))
        {
            sb.Append($"  {deviceType}: [\n");
            foreach (var member in members)
            {
                sb.Append("    ");
                sb.Append(EmitTsDescriptor(member));
                sb.Append(",\n");
            }

            sb.Append("  ],\n");
        }

        sb.Append("} as const satisfies Record<string, readonly CanonicalCapabilityDescriptor[]>\n");
    }

    private static string EmitTsDescriptor(CanonicalCapabilityDescriptor d)
    {
        var sb = new StringBuilder();
        sb.Append("{ key: '");
        sb.Append(d.Key);
        sb.Append("', kind: '");
        sb.Append(d.Kind.ToString());
        sb.Append("', label: ");
        sb.Append(TsString(d.Label));

        if (d.Unit is not null)
        {
            sb.Append(", unit: '");
            sb.Append(d.Unit);
            sb.Append('\'');
        }

        if (d.Min is { } min)
        {
            sb.Append(", min: ");
            sb.Append(TsNumber(min));
        }

        if (d.Max is { } max)
        {
            sb.Append(", max: ");
            sb.Append(TsNumber(max));
        }

        if (d.Step is { } step)
        {
            sb.Append(", step: ");
            sb.Append(TsNumber(step));
        }

        if (d.AllowedTokens is { } tokens)
        {
            sb.Append(", allowedTokens: [");
            sb.Append(string.Join(", ", tokens.Select(t => $"'{t}'")));
            sb.Append(']');
        }

        if (d.Role is { } role)
        {
            sb.Append(", role: '");
            sb.Append(role.ToString());
            sb.Append('\'');
        }

        if (d.IsCommand)
        {
            sb.Append(", isCommand: true");
        }

        if (d.RestingTokens is { } resting)
        {
            sb.Append(", restingTokens: [");
            sb.Append(string.Join(", ", resting.Select(t => $"'{t}'")));
            sb.Append(']');
        }

        if (d.SupersededBy is { } supersededBy)
        {
            sb.Append(", supersededBy: '");
            sb.Append(supersededBy);
            sb.Append('\'');
        }

        sb.Append(" }");
        return sb.ToString();
    }

    private static string TsString(string value) =>
        "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    private static string TsNumber(double value) =>
        value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    private static List<Type> TokenClasses()
    {
        var seen = new HashSet<Type>();
        var ordered = new List<Type>();
        foreach (DeviceType deviceType in Enum.GetValues<DeviceType>())
        {
            if (deviceType == DeviceType.Unknown)
            {
                continue;
            }

            var recordType = typeof(CanonicalDevice).Assembly
                .GetType($"{typeof(CanonicalDevice).Namespace}.{deviceType}Device")!;
            foreach (var member in CanonicalModel.EnumerateCapabilityMembers(recordType))
            {
                var attr = member.GetCustomAttribute<CanonicalEnumAttribute>(false);
                if (attr is not null && seen.Add(attr.TokensType))
                {
                    ordered.Add(attr.TokensType);
                }
            }
        }

        return ordered;
    }

    private static string TokenSchemaVar(Type tokensType) =>
        CanonicalModel.CamelCase(TokenTypeName(tokensType)) + "Schema";

    private static string TokenTypeName(Type tokensType)
    {
        var name = tokensType.Name;
        return name.EndsWith("Tokens", StringComparison.Ordinal)
            ? name[..^1]
            : name;
    }
}
