namespace Reeve.Mobile.Core.Abstractions;

public interface IShortcutPublisher
{
    Task RemoveAllAsync();

    Task DisablePinnedAsync(string message);

    Task EnablePinnedAsync();
}

public sealed record ShortcutEntry(
    Guid DeviceId,
    int? ChannelIndex,
    string ShortLabel,
    string LongLabel,
    int RankIndex);
