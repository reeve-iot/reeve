namespace Reeve.Application.Generations;

public interface IConfigView<out TState> where TState : class
{
    TState Current => TryGet() ?? throw new ConfigurationNotLoadedException(typeof(TState).Name);

    event Action Changed
    {
        add { }
        remove { }
    }

    TState? TryGet();
}
