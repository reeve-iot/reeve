using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class HostDialogService : IDialogService
{
    public Task DisplayAlertAsync(string title, string message, string cancel)
    {
        return MainThread.InvokeOnMainThreadAsync(() => CurrentPage().DisplayAlertAsync(title, message, cancel));
    }

    public Task<bool> DisplayConfirmAsync(string title, string message, string accept, string cancel)
    {
        return MainThread.InvokeOnMainThreadAsync(() => CurrentPage().DisplayAlertAsync(title, message, accept, cancel));
    }

    public Task<string?> DisplayPromptAsync(string title, string message, string accept = "OK", string cancel = "Cancel", string? placeholder = null, int maxLength = -1, KeyboardType? keyboard = null, string initialValue = "")
    {
        var mauiKeyboard = keyboard switch
        {
            KeyboardType.Chat => Microsoft.Maui.Keyboard.Chat,
            KeyboardType.Email => Microsoft.Maui.Keyboard.Email,
            KeyboardType.Numeric => Microsoft.Maui.Keyboard.Numeric,
            KeyboardType.Telephone => Microsoft.Maui.Keyboard.Telephone,
            KeyboardType.Url => Microsoft.Maui.Keyboard.Url,
            _ => Microsoft.Maui.Keyboard.Default
        };

        return MainThread.InvokeOnMainThreadAsync(() => CurrentPage().DisplayPromptAsync(title, message, accept, cancel, placeholder, maxLength, mauiKeyboard, initialValue));
    }

    private static Page CurrentPage() =>
        ShellHostPage.Current
        ?? throw new InvalidOperationException("No live host page is available to host a dialog.");
}
