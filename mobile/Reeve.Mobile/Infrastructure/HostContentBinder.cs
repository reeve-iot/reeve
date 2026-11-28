using Microsoft.Maui.Controls;

namespace Reeve.Mobile.Infrastructure;

internal static class HostContentBinder
{
    public static void HostPageContent(ContentView host, ContentPage page)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(page);

        host.BindingContext = page.BindingContext;
        host.Content = page.Content;
    }
}
