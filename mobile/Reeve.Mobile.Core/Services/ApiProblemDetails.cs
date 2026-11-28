using System.Net.Http.Json;
using System.Text.Json;

namespace Reeve.Mobile.Core.Services;

public static class ApiProblemDetails
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static async Task<ApiException> CreateExceptionAsync(HttpResponseMessage response, CancellationToken token)
    {
        var message = response.ReasonPhrase ?? "The request failed.";
        string? code = null;
        if (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                var problem = await response.Content.ReadFromJsonAsync<Payload>(Options, token).ConfigureAwait(false);
                code = problem?.ErrorCode;
                message = !string.IsNullOrWhiteSpace(problem?.Detail) ? problem.Detail
                    : !string.IsNullOrWhiteSpace(problem?.Title) ? problem.Title : message;
            }
            catch { }
        }

        var retryHeader = response.Headers.RetryAfter;
        var retryAfter = retryHeader?.Delta ?? (retryHeader?.Date is DateTimeOffset date ? date - DateTimeOffset.UtcNow : null);
        return new ApiException((int)response.StatusCode, message, code, retryAfter);
    }

    private sealed record Payload(string? Title, string? Detail, string? ErrorCode);
}
