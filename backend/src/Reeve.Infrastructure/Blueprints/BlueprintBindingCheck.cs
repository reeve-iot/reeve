using Reeve.Application.Blueprints;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintBindingCheck(BlueprintBindingValidator bindingValidator)
{
    public async Task<BindingValidationResult> CheckAsync(
        string blueprintId, IReadOnlyList<BlueprintInputDefinition> inputDefinitions,
        IReadOnlyDictionary<string, object?> bindings, Guid homeId, CancellationToken cancellationToken)
    {
        if (homeId != Guid.Empty)
            return await bindingValidator.ValidateAsync(blueprintId, inputDefinitions, bindings, homeId, cancellationToken);

        var errors = BlueprintBindings.SchemaErrors(inputDefinitions, bindings);
        return new BindingValidationResult(errors.Count == 0, errors);
    }

    public async Task EnsureValidAsync(
        string blueprintId, IReadOnlyList<BlueprintInputDefinition> inputDefinitions,
        IReadOnlyDictionary<string, object?> bindings, Guid homeId, CancellationToken cancellationToken)
    {
        var validationResult = await bindingValidator.ValidateAsync(
            blueprintId, inputDefinitions, bindings, homeId, cancellationToken);
        if (!validationResult.IsValid)
            throw new BlueprintInputBindingValidationException(blueprintId, validationResult.Errors);
    }
}
