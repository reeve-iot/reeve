using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Authentication.Sessions;

public sealed class SessionOptionsValidator : IValidateOptions<SessionOptions>
{
    public ValidateOptionsResult Validate(string? name, SessionOptions options)
    {
        var key = $"{SessionOptions.SectionName}:{nameof(SessionOptions.SlideIntervalMinutes)}";
        if (options.SlideIntervalMinutes <= 0)
        {
            return ValidateOptionsResult.Fail($"{key} must be a positive number of minutes.");
        }

        var interval = TimeSpan.FromMinutes(options.SlideIntervalMinutes);
        var sessionLifetime = TimeSpan.FromDays(options.LifetimeDays);
        var cookieLifetime = SessionCookieAuthenticationHandler.CookieLifetime;
        var shortest = sessionLifetime < cookieLifetime ? sessionLifetime : cookieLifetime;

        return interval < shortest
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"{key} ({options.SlideIntervalMinutes}) must be below both the session lifetime "
                + $"({options.LifetimeDays} days) and the session cookie lifetime ({cookieLifetime.TotalDays} days); "
                + "keep it far below them, since an idle session expires up to one interval early.");
    }
}
