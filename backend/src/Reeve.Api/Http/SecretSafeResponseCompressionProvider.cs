using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Options;

namespace Reeve.Api.Http;

public sealed class SecretSafeResponseCompressionProvider(IServiceProvider services, IOptions<ResponseCompressionOptions> options)
    : ResponseCompressionProvider(services, options)
{
    public override bool ShouldCompressResponse(HttpContext context) =>
        IsEligible(context) && base.ShouldCompressResponse(context);

    private static bool IsEligible(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            return false;

        if (context.Request.Path.StartsWithSegments("/api/auth", StringComparison.OrdinalIgnoreCase))
            return false;

        var metadata = context.GetEndpoint()?.Metadata;
        return metadata?.GetMetadata<ControllerActionDescriptor>() is not null
            && metadata.GetMetadata<NoResponseCompressionAttribute>() is null;
    }
}
