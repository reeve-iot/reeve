namespace Reeve.Mobile.Core.Abstractions;

public interface IOidcAuthenticator
{
    Task<Uri> AuthenticateAsync(Uri startUri, Uri callbackUri, CancellationToken cancellationToken = default);
}
