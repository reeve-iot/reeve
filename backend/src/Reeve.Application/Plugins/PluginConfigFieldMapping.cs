using Reeve.Contracts;
using Reeve.PluginAbstractions;

namespace Reeve.Application.Plugins;

public static class PluginConfigFieldMapping
{
    public static PluginConfigFieldResponse ToResponse(this PluginConfigField field) =>
        new(field.Name, field.Label, field.Type.ToString(), field.Required, field.Sensitive, field.DefaultValue, field.Description)
        {
            Options = field.Type == PluginConfigFieldType.Select && field.Options is { Count: > 0 } options
                ? options.Select(option => new PluginConfigFieldOptionResponse(option.Value, option.Label)).ToArray()
                : null,
        };
}
