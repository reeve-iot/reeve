using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Automations.Reconciling;

namespace Reeve.Infrastructure.Tests.Automations.Matching;

internal sealed class AutomationView : IConfigView<AutomationState>
{
    public AutomationState? State { get; set; }

    public AutomationState? TryGet() => State;

    public static AutomationState StateOf(params (string TypeId, string ConfigurationJson)[] triggers)
    {
        var automation = new AutomationRow(Guid.NewGuid(), "Auto", true, Guid.NewGuid(), null, false, Guid.NewGuid(), AutomationTriggerMatchMode.Any);
        return AutomationState.Build(
            [automation],
            [.. triggers.Select(trigger => new TriggerRow(Guid.NewGuid(), automation.Id, trigger.TypeId, trigger.ConfigurationJson, true))]);
    }
}

internal sealed class WarningLog<T> : ILogger<T>
{
    public List<string> Warnings { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
    }
}
