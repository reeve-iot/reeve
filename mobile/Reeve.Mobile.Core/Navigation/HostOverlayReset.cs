namespace Reeve.Mobile.Core.Navigation;

public static class HostOverlayReset
{
    public static async Task DismissAsync(IModalStackNavigation modalStack, ISheetOverlayHost sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);

        await ModalStackDrain.DrainAsync(modalStack).ConfigureAwait(false);
        sheet.CloseSheet();
    }
}
