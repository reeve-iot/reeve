namespace Reeve.Application.Generations;

public interface IConfigView<out TState> where TState : class
{
    TState? TryGet();
}
