using System.Windows.Input;
using Microsoft.Maui.Controls.Shapes;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

using Application = Microsoft.Maui.Controls.Application;

public sealed class HostSignOutSheet : ISignOutSheet
{
    public void Show(ICommand confirmCommand, ICommand cancelCommand)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var host = ShellHostPage.Current;
            host?.ShowSheet(BuildContent(FromTheHost(confirmCommand), cancelCommand));
        });
    }

    public void Close()
    {
        MainThread.BeginInvokeOnMainThread(() => ShellHostPage.Current?.CloseSheet());
    }

    private static Command FromTheHost(ICommand confirmCommand) =>
        new(async () =>
        {
            if (ShellHostPage.Current is { } host)
            {
                await host.DismissHostOverlaysAsync();
            }

            confirmCommand.Execute(null);
        });

    private static View BuildContent(ICommand confirmCommand, ICommand cancelCommand)
    {
        var title = new Label { Text = "Sign out of Reeve?" };
        ApplyStyle(title, "TitleText");

        var body = new Label { Text = "You will need your home server address and password to sign back in." };
        ApplyStyle(body, "MetaText");

        var cancel = new Button
        {
            Text = "Cancel",
            Command = cancelCommand,
            MinimumHeightRequest = 48,
            MinimumWidthRequest = 96,
            HorizontalOptions = LayoutOptions.Fill,
        };
        ApplyStyle(cancel, "ButtonOutline");

        var signOut = new Button
        {
            Text = "Sign out",
            Command = confirmCommand,
            MinimumHeightRequest = 48,
            MinimumWidthRequest = 96,
            HorizontalOptions = LayoutOptions.Fill,
            BackgroundColor = ResourceColor("Err", Colors.Firebrick),
            TextColor = ResourceColor("ErrInk", Colors.White),
        };

        var buttons = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Star),
            },
            ColumnSpacing = 12,
        };
        buttons.Add(cancel, 0, 0);
        buttons.Add(signOut, 1, 0);

        var stack = new VerticalStackLayout
        {
            Spacing = 16,
            Padding = new Thickness(20, 20, 20, 28),
            Children = { title, body, buttons },
        };

        return new Border
        {
            StrokeThickness = 0,
            BackgroundColor = ResourceColor("Sur", Colors.Black),
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(28, 28, 0, 0) },
            Content = stack,
        };
    }

    private static void ApplyStyle(VisualElement element, string styleKey)
    {
        if (Application.Current?.Resources.TryGetValue(styleKey, out var value) == true && value is Style style)
        {
            element.Style = style;
        }
    }

    private static Color ResourceColor(string key, Color fallback)
    {
        var app = Application.Current;
        var suffix = app?.RequestedTheme == AppTheme.Light ? "Light" : "Dark";
        return app?.Resources.TryGetValue(key + suffix, out var value) == true && value is Color color
            ? color
            : fallback;
    }
}
