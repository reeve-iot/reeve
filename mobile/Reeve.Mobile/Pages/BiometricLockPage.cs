using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Pages;

public sealed class BiometricLockPage : ContentPage
{
    private readonly VerticalStackLayout choices;
    private readonly Action moveToBackground;
    private TaskCompletionSource<BiometricLockChoice>? pendingChoice;

    public BiometricLockPage(Action moveToBackground)
    {
        this.moveToBackground = moveToBackground;
        this.SetAppThemeColor(BackgroundColorProperty, Resolve("InkLight"), Resolve("InkDark"));

        var message = new Label
        {
            Text = "Reeve is locked",
            HorizontalTextAlignment = TextAlignment.Center,
        };
        ApplyStyle(message, "TitleText");

        var unlock = new Button { Text = "Unlock", HorizontalOptions = LayoutOptions.Fill };
        ApplyStyle(unlock, "ActionButtonBrand");
        unlock.Clicked += (_, _) => Choose(BiometricLockChoice.Unlock);

        var signOut = new Button { Text = "Sign out", HorizontalOptions = LayoutOptions.Fill };
        ApplyStyle(signOut, "ActionButton");
        signOut.Clicked += (_, _) => Choose(BiometricLockChoice.SignOut);

        choices = new VerticalStackLayout
        {
            Spacing = 12,
            Padding = new Thickness(32, 0),
            VerticalOptions = LayoutOptions.Center,
            IsVisible = false,
            Children = { message, unlock, signOut },
        };

        Content = choices;
    }

    public Task<BiometricLockChoice> AskAsync()
    {
        pendingChoice ??= new TaskCompletionSource<BiometricLockChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        choices.IsVisible = true;
        return pendingChoice.Task;
    }

    protected override bool OnBackButtonPressed()
    {
        moveToBackground();
        return true;
    }

    private void Choose(BiometricLockChoice choice)
    {
        var pending = pendingChoice;
        pendingChoice = null;
        choices.IsVisible = false;
        pending?.TrySetResult(choice);
    }

    private static void ApplyStyle(VisualElement element, string styleKey)
    {
        if (Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(styleKey, out var value) == true
            && value is Style style)
        {
            element.Style = style;
        }
    }

    private static Color Resolve(string key) =>
        Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color color
            ? color
            : Colors.Black;
}
