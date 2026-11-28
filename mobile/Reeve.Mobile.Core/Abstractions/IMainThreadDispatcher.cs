namespace Reeve.Mobile.Core.Abstractions;

public interface IMainThreadDispatcher
{
    void Post(Action action);
}
