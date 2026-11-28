namespace Reeve.Mobile.Core.Abstractions;

public interface IWebViewSessionBridge
{
    void Prepare(string? baseUrl);

    void Clear(string? baseUrl);
}
