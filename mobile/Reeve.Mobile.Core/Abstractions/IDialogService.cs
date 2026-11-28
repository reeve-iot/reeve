namespace Reeve.Mobile.Core.Abstractions;

public interface IDialogService
{
    Task DisplayAlertAsync(string title, string message, string cancel);

    Task<bool> DisplayConfirmAsync(string title, string message, string accept, string cancel);
    Task<string?> DisplayPromptAsync(string title, string message, string accept = "OK", string cancel = "Cancel", string? placeholder = null, int maxLength = -1, KeyboardType? keyboard = null, string initialValue = "");
}

public enum KeyboardType
{
    Default,
    Text,
    Chat,
    Email,
    Numeric,
    Telephone,
    Url
}
