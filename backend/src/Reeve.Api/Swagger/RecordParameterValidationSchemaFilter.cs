using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.OpenApi;
using Reeve.Contracts.Validation;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Reeve.Api.Swagger;

public sealed class RecordParameterValidationSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (schema is not OpenApiSchema target || target.Properties is not { Count: > 0 })
        {
            return;
        }

        foreach (var parameter in PrimaryConstructorParameters(context.Type))
        {
            if (parameter.Name is null)
            {
                continue;
            }

            var attributes = parameter.GetCustomAttributes<ValidationAttribute>(inherit: true).ToList();
            if (attributes.Count == 0)
            {
                continue;
            }

            if (!TryResolveSchemaProperty(target, context.Type, parameter.Name, out var jsonName, out var property))
            {
                continue;
            }

            foreach (var attribute in attributes)
            {
                ApplyAttribute(attribute, property);
            }

            if (attributes.Any(a => a is RequiredAttribute) && !parameter.HasDefaultValue)
            {
                target.Required ??= new HashSet<string>(StringComparer.Ordinal);
                target.Required.Add(jsonName);
            }
        }
    }

    private static void ApplyAttribute(ValidationAttribute attribute, OpenApiSchema property)
    {
        switch (attribute)
        {
            case RangeAttribute range:
                if (FormatBound(range.Minimum) is { } min)
                {
                    property.Minimum = min;
                }

                if (FormatBound(range.Maximum) is { } max)
                {
                    property.Maximum = max;
                }

                break;

            case MaxLengthAttribute { Length: >= 0 } maxLength:
                if (IsArray(property))
                {
                    property.MaxItems = maxLength.Length;
                }
                else
                {
                    property.MaxLength = maxLength.Length;
                }

                break;

            case MinLengthAttribute { Length: >= 0 } minLength:
                if (IsArray(property))
                {
                    property.MinItems = minLength.Length;
                }
                else
                {
                    property.MinLength = minLength.Length;
                }

                break;

            case MaxItemsAttribute maxItems:
                property.MaxItems = maxItems.Count;
                break;

            case StringLengthAttribute stringLength:
                property.MaxLength = stringLength.MaximumLength;
                if (stringLength.MinimumLength > 0)
                {
                    property.MinLength = stringLength.MinimumLength;
                }

                break;

            case RegularExpressionAttribute { Pattern: { Length: > 0 } pattern }:
                property.Pattern = pattern;
                break;
        }
    }

    private static bool IsArray(OpenApiSchema property)
        => property.Type is not null && property.Type.Value.HasFlag(JsonSchemaType.Array);

    private static string? FormatBound(object? value)
    {
        var text = value switch
        {
            null => null,
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };

        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? text : null;
    }

    private static IEnumerable<ParameterInfo> PrimaryConstructorParameters(Type type)
    {
        var constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        if (constructors.Length == 0)
        {
            return [];
        }

        var candidates = constructors
            .Where(c => c.GetParameters() is not [{ } only] || only.ParameterType != type)
            .ToList();

        return candidates.Count == 0 ? [] : candidates.MaxBy(c => c.GetParameters().Length)!.GetParameters();
    }

    private static bool TryResolveSchemaProperty(
        OpenApiSchema schema,
        Type type,
        string parameterName,
        out string jsonName,
        out OpenApiSchema property)
    {
        jsonName = string.Empty;
        property = null!;

        var member = type.GetProperty(parameterName, BindingFlags.Public | BindingFlags.Instance);
        var declared = member?.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name;

        foreach (var candidate in new[] { declared, CamelCase(parameterName), parameterName })
        {
            if (candidate is not null && schema.Properties!.TryGetValue(candidate, out var found))
            {
                jsonName = candidate;
                return Unwrap(found, out property);
            }
        }

        foreach (var (key, value) in schema.Properties!)
        {
            if (string.Equals(key, parameterName, StringComparison.OrdinalIgnoreCase))
            {
                jsonName = key;
                return Unwrap(value, out property);
            }
        }

        return false;
    }

    private static bool Unwrap(IOpenApiSchema candidate, out OpenApiSchema property)
    {
        if (candidate is OpenApiSchema concrete)
        {
            property = concrete;
            return true;
        }

        property = null!;
        return false;
    }

    private static string CamelCase(string value)
        => value.Length > 0 && char.IsUpper(value[0])
            ? char.ToLowerInvariant(value[0]) + value[1..]
            : value;
}
