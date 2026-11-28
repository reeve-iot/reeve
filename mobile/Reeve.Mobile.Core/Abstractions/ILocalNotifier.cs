namespace Reeve.Mobile.Core.Abstractions;

public enum LocalNotificationImportance
{
    Low,

    Default,

    High,
}

public interface ILocalNotifier
{
    void Show(string title, string message, LocalNotificationImportance importance);
}
