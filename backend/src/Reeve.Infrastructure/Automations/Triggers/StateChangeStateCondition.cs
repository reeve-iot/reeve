using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed class StateChangeStateCondition(IServiceScopeFactory scopeFactory) : ITriggerStateCondition
{
    public string TriggerTypeId => "StateChange";

    public bool DescribesState(IReadOnlyDictionary<string, string> config)
    {
        if (!string.IsNullOrWhiteSpace(config.GetValueOrDefault("fromValue")))
        {
            return false;
        }

        if (!StateChangeComparison.TryResolveOperator(
                config.GetValueOrDefault(StateChangeComparison.OperatorConfigKey), out _))
        {
            return false;
        }

        if (Guid.TryParse(config.GetValueOrDefault("helperId"), out _))
        {
            return true;
        }

        return Guid.TryParse(config.GetValueOrDefault("deviceId"), out _)
            && !string.IsNullOrWhiteSpace(config.GetValueOrDefault("canonicalCapabilityKey"));
    }

    public async ValueTask<bool?> IsSatisfiedAsync(
        IReadOnlyDictionary<string, string> config,
        CancellationToken cancellationToken)
    {
        if (!DescribesState(config))
        {
            return null;
        }

        StateChangeComparison.TryResolveOperator(
            config.GetValueOrDefault(StateChangeComparison.OperatorConfigKey), out var @operator);
        var target = config.GetValueOrDefault("toValue");

        if (Guid.TryParse(config.GetValueOrDefault("helperId"), out var helperId))
        {
            var helperValue = await ReadHelperValueAsync(helperId, cancellationToken).ConfigureAwait(false);
            return helperValue is null
                ? null
                : StateChangeComparison.Satisfies(
                    @operator, helperValue, StateChangeValue.Of(target, StateChangeValueForm.HelperJson));
        }

        if (!Guid.TryParse(config.GetValueOrDefault("deviceId"), out var deviceId))
            return null;

        var capabilityKey = config.GetValueOrDefault("canonicalCapabilityKey");

        var read = await CanonicalCapabilityValueReader
            .TryReadAsync(scopeFactory, deviceId, capabilityKey, cancellationToken)
            .ConfigureAwait(false);

        return read?.Value is not { } value
            ? null
            : StateChangeComparison.Satisfies(
                @operator, value, StateChangeValue.Of(target, StateChangeValue.FormOfCapability(capabilityKey)));
    }

    private async Task<string?> ReadHelperValueAsync(Guid helperId, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            return await db.Helpers
                .AsNoTracking()
                .Where(helper => helper.Id == helperId)
                .Select(helper => helper.ValueJson)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
