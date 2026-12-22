using System.Net;

namespace Reeve.Mobile.Core.Services;

public static class ApiHttpHandlerFactory
{
    public static HttpMessageHandler Create(CookieContainer cookies) => new HttpClientHandler
    {
        UseCookies = true,
        CookieContainer = cookies,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
    };
}
