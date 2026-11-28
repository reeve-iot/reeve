namespace Reeve.Application.Abstractions;

public interface IPluginRollFleetGate
{
    bool TryRefuse([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? refusal);
}
