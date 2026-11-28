namespace Reeve.Mobile.Core.Abstractions;

public interface IFavouritesChangeSignal
{
    event EventHandler? Changed;
}
