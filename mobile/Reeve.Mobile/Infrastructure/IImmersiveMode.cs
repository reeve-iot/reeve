namespace Reeve.Mobile.Infrastructure;

public interface IImmersiveMode
{
    IDisposable Enter(Page page, Action onBack);
}
