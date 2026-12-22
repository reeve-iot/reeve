namespace Reeve.Application.Authentication;

public interface IOidcSessionRefresh
{
    void Request(string sessionKey);
}
