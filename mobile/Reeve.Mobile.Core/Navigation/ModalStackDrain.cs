namespace Reeve.Mobile.Core.Navigation;

public static class ModalStackDrain
{
    public static async Task DrainAsync(IModalStackNavigation navigation)
    {
        ArgumentNullException.ThrowIfNull(navigation);

        while (navigation.ModalStackCount > 0)
        {
            await navigation.PopModalAsync().ConfigureAwait(false);
        }
    }
}
