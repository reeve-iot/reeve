using System.IO.Compression;
using Microsoft.AspNetCore.ResponseCompression;

namespace Reeve.Api.Http;

public static class ResponseCompressionSetup
{
    public static IServiceCollection AddReeveResponseCompression(this IServiceCollection services)
    {
        services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
            options.MimeTypes = ["application/json", "application/problem+json"];
        });
        services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Optimal);
        services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
        services.AddSingleton<IResponseCompressionProvider, SecretSafeResponseCompressionProvider>();
        return services;
    }
}
