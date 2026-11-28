using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Generations;

public static class DeferredActivation
{
    public static bool ActivateKey<TState, TKeyState>(IClusterGenerations generations, IGeneration builtOn, string aggregateType, Func<TState, TKeyState?> keyStateOf, TKeyState builtFrom, Action<IGeneration> install)
        where TState : class where TKeyState : class
    {
        var target = builtOn;
        while (true)
        {
            var on = target;
            if (on.TryActivate(aggregateType, () => install(generations.Current!))) return true;
            var current = generations.Current;
            if (current is null) return false;
            if (!ReferenceEquals(keyStateOf(current.Get<TState>(aggregateType)), builtFrom)) return false;
            target = current;
        }
    }

    public static bool ActivateAcrossTypes(IClusterGenerations generations, IGeneration builtOn, string activatingType, IReadOnlyCollection<string> otherTypes, Action<IGeneration> install)
    {
        var activated = false;
        builtOn.TryActivate(activatingType, () =>
        {
            var current = generations.Current!;
            foreach (var type in otherTypes)
            {
                if (!ReferenceEquals(current.Get(type), builtOn.Get(type))) return;
            }
            install(current);
            activated = true;
        });
        return activated;
    }
}
