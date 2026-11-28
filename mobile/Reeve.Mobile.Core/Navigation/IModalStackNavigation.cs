namespace Reeve.Mobile.Core.Navigation;

public interface IModalStackNavigation
{
    int ModalStackCount { get; }

    Task PopModalAsync();
}
