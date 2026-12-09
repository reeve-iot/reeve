using System.Globalization;
using Microsoft.AspNetCore.Http;
using Reeve.Application.Abstractions;

namespace Reeve.Api.E2E;

public sealed class E2ETestClock : ISystemClock
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly TestableSystemClock _globalClock;

    public E2ETestClock(IHttpContextAccessor httpContextAccessor, TestableSystemClock globalClock)
    {
        _httpContextAccessor = httpContextAccessor;
        _globalClock = globalClock;
    }

    public DateTimeOffset UtcNow
    {
        get
        {
            var context = _httpContextAccessor.HttpContext;
            if (context?.Request.Headers.TryGetValue("X-Test-Now", out var headerValue) == true &&
                DateTimeOffset.TryParse(headerValue.ToString(), CultureInfo.InvariantCulture, out var parsedDate))
            {
                return parsedDate;
            }

            return _globalClock.UtcNow;
        }
    }

    public void SetNow(DateTimeOffset now) => _globalClock.SetNow(now);

    public void AdvanceTime(TimeSpan duration) => _globalClock.AdvanceTime(duration);

    public void Reset() => _globalClock.Reset();
}
