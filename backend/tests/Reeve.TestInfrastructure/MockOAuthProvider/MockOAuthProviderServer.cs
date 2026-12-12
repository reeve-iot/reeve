using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Reeve.TestInfrastructure.MockOAuthProvider;

public sealed class MockOAuthProviderServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly ConcurrentDictionary<string, AuthCodeEntry> authCodes = new();
    private readonly ConcurrentDictionary<string, RefreshEntry> refreshTokens = new();

    public string BaseUrl { get; private set; }

    public string ExpectedClientId { get; }

    public string ExpectedClientSecret { get; }

    public bool RefreshCalled { get; private set; }

    public (HttpStatusCode Status, string Body)? NextTokenResponseOverride { get; set; }

    private MockOAuthProviderServer(WebApplication app, string baseUrl, string clientId, string clientSecret)
    {
        this.app = app;
        BaseUrl = baseUrl;
        ExpectedClientId = clientId;
        ExpectedClientSecret = clientSecret;
    }

    public static async Task<MockOAuthProviderServer> StartAsync(string clientId = "test-client", string clientSecret = "test-secret")
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        var server = new MockOAuthProviderServer(app, string.Empty, clientId, clientSecret);
        server.MapEndpoints();
        await app.StartAsync();
        server.BaseUrl = app.Urls.First();
        return server;
    }

    private void MapEndpoints()
    {
        app.MapGet("/authorize", async (HttpRequest req, HttpResponse resp) =>
        {
            var q = req.Query;
            var clientId = q["client_id"].ToString();
            var redirectUri = q["redirect_uri"].ToString();
            var state = q["state"].ToString();
            var codeChallenge = q["code_challenge"].ToString();
            var method = q["code_challenge_method"].ToString();
            if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(redirectUri))
            {
                resp.StatusCode = 400;
                await resp.WriteAsync("missing_required_parameters");
                return;
            }
            var code = GenerateOpaqueToken();
            authCodes[code] = new AuthCodeEntry(clientId, redirectUri, codeChallenge, method);

            var sep = redirectUri.Contains('?') ? '&' : '?';
            var url = $"{redirectUri}{sep}code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}";
            resp.Redirect(url, permanent: false);
        });

        app.MapPost("/token", (HttpRequest req, HttpResponse resp) => HandleTokenAsync(req, resp));
    }

    private async Task HandleTokenAsync(HttpRequest req, HttpResponse resp)
    {
        if (NextTokenResponseOverride is { } ov)
        {
            NextTokenResponseOverride = null;
            resp.StatusCode = (int)ov.Status;
            resp.ContentType = "application/json";
            await resp.WriteAsync(ov.Body);
            return;
        }

        var form = await req.ReadFormAsync();
        var grant = form["grant_type"].ToString();
        var clientId = form["client_id"].ToString();
        var clientSecret = form["client_secret"].ToString();
        if (clientId != ExpectedClientId || clientSecret != ExpectedClientSecret)
        {
            resp.StatusCode = 401;
            await resp.WriteAsync("invalid_client");
            return;
        }

        if (grant == "authorization_code")
        {
            await HandleAuthorizationCodeGrantAsync(form, clientId, resp);
            return;
        }

        if (grant == "refresh_token")
        {
            await HandleRefreshGrantAsync(form, resp);
            return;
        }

        resp.StatusCode = 400;
        await resp.WriteAsync("{\"error\":\"unsupported_grant_type\"}");
    }

    private async Task HandleAuthorizationCodeGrantAsync(IFormCollection form, string clientId, HttpResponse resp)
    {
        var code = form["code"].ToString();
        var verifier = form["code_verifier"].ToString();
        if (!authCodes.TryRemove(code, out var entry))
        {
            resp.StatusCode = 400;
            await resp.WriteAsync("{\"error\":\"invalid_grant\"}");
            return;
        }
        if (!string.IsNullOrEmpty(entry.CodeChallenge))
        {
            if (string.IsNullOrEmpty(verifier))
            {
                resp.StatusCode = 400;
                await resp.WriteAsync("{\"error\":\"invalid_request\",\"error_description\":\"code_verifier required\"}");
                return;
            }
            var expectedChallenge = UrlSafeSha256(verifier);
            if (!string.Equals(expectedChallenge, entry.CodeChallenge, StringComparison.Ordinal))
            {
                resp.StatusCode = 400;
                await resp.WriteAsync("{\"error\":\"invalid_grant\",\"error_description\":\"code_verifier does not match challenge\"}");
                return;
            }
        }
        var accessToken = GenerateOpaqueToken();
        var refreshToken = GenerateOpaqueToken();
        refreshTokens[refreshToken] = new RefreshEntry(clientId);
        resp.ContentType = "application/json";
        await resp.WriteAsync($"{{\"access_token\":\"{accessToken}\",\"refresh_token\":\"{refreshToken}\",\"expires_in\":3600,\"token_type\":\"Bearer\",\"scope\":\"user-read-playback-state user-modify-playback-state user-read-currently-playing\"}}");
    }

    private async Task HandleRefreshGrantAsync(IFormCollection form, HttpResponse resp)
    {
        RefreshCalled = true;
        var refreshToken = form["refresh_token"].ToString();
        if (!refreshTokens.ContainsKey(refreshToken))
        {
            resp.StatusCode = 400;
            await resp.WriteAsync("{\"error\":\"invalid_grant\"}");
            return;
        }
        var newAccess = GenerateOpaqueToken();
        resp.ContentType = "application/json";
        await resp.WriteAsync($"{{\"access_token\":\"{newAccess}\",\"expires_in\":3600,\"token_type\":\"Bearer\"}}");
    }

    private static string GenerateOpaqueToken()
    {
        Span<byte> bytes = stackalloc byte[24];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string UrlSafeSha256(string verifier)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.ASCII.GetBytes(verifier), hash);
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }

    private sealed record AuthCodeEntry(string ClientId, string RedirectUri, string? CodeChallenge, string? CodeChallengeMethod);
    private sealed record RefreshEntry(string ClientId);
}
