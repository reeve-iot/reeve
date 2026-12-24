using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Reeve.Api.Configuration;

public static class ForwardedHeadersSetup
{
    public const string SectionName = "ForwardedHeaders";

    public static readonly IReadOnlyList<string> DefaultTrustedNetworks =
        ["127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"];

    private static readonly char[] ListSeparators = [',', ';', ' ', '\t', '\r', '\n'];
    private const StringSplitOptions SplitOptions = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(10);
    private static long lastIgnoredWarningTimestamp;
    private static long lastUncountedProxyWarningTimestamp;

    public static ForwardedHeadersOptions? Build(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        if (!section.GetValue("Enabled", false))
        {
            return null;
        }

        var headerName = ForwardedForHeaderName(configuration);
        if (string.Equals(headerName, ForwardedHeadersDefaults.XOriginalForHeaderName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"ForwardedHeaders:ForwardedForHeaderName must not be '{ForwardedHeadersDefaults.XOriginalForHeaderName}': " +
                "the middleware strips it from every request before it is read, so it would never be honoured.");
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardedForHeaderName = headerName,
        };

        if (section.GetValue<int?>("ForwardLimit") is > 0 and var forwardLimit)
        {
            options.ForwardLimit = forwardLimit;
        }

        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var proxy in section.GetSection("KnownProxies").Get<string[]>() ?? [])
        {
            AddProxy(options, "KnownProxies", proxy);
        }

        foreach (var cidr in section.GetSection("KnownNetworks").Get<string[]>() ?? [])
        {
            AddNetwork(options, "KnownNetworks", cidr);
        }

        foreach (var entry in (section["TrustedNetworks"] ?? "").Split(ListSeparators, SplitOptions))
        {
            if (entry.Contains('/'))
            {
                AddNetwork(options, "TrustedNetworks", entry);
            }
            else
            {
                AddProxy(options, "TrustedNetworks", entry);
            }
        }

        if (options.KnownProxies.Count == 0 && options.KnownIPNetworks.Count == 0)
        {
            foreach (var cidr in DefaultTrustedNetworks)
            {
                AddNetwork(options, "default", cidr);
            }
        }

        return options;
    }

    public static string ForwardedForHeaderName(IConfiguration configuration) =>
        configuration.GetSection(SectionName)["ForwardedForHeaderName"]?.Trim() is { Length: > 0 } name
            ? name
            : ForwardedHeadersDefaults.XForwardedForHeaderName;

    public static bool ForwardedForWasIgnored(HttpContext context, string forwardedForHeaderName) =>
        context.Request.Headers.ContainsKey(forwardedForHeaderName)
        && !context.Request.Headers.ContainsKey(ForwardedHeadersDefaults.XOriginalForHeaderName);

    public static bool TrustedHopCountedAsClient(HttpContext context, string forwardedForHeaderName, ForwardedHeadersOptions options) =>
        context.Request.Headers.ContainsKey(ForwardedHeadersDefaults.XOriginalForHeaderName)
        && context.Request.Headers.ContainsKey(forwardedForHeaderName)
        && context.Connection.RemoteIpAddress is { } counted
        && IsTrusted(options, counted.IsIPv4MappedToIPv6 ? counted.MapToIPv4() : counted);

    private static bool IsTrusted(ForwardedHeadersOptions options, IPAddress address) =>
        options.KnownProxies.Contains(address) || options.KnownIPNetworks.Any(network => network.Contains(address));

    public static IApplicationBuilder UseClientAddress(this IApplicationBuilder app, IConfiguration configuration, ILogger logger)
    {
        app.Use((context, next) =>
        {
            context.Request.Headers.Remove(ForwardedHeadersDefaults.XOriginalForHeaderName);
            return next(context);
        });

        var headerName = ForwardedForHeaderName(configuration);
        if (Build(configuration) is { } options)
        {
            app.UseForwardedHeaders(options);
            app.UseHttpsForSecureWebSockets();
            app.UseUncountedProxyWarning(headerName, options, logger);
        }

        return app.UseIgnoredForwardedForWarning(headerName, logger);
    }

    private static void UseHttpsForSecureWebSockets(this IApplicationBuilder app)
    {
        app.Use((context, next) =>
        {
            if (string.Equals(context.Request.Scheme, Uri.UriSchemeWss, StringComparison.OrdinalIgnoreCase))
            {
                context.Request.Scheme = Uri.UriSchemeHttps;
            }

            return next(context);
        });
    }

    private static void UseUncountedProxyWarning(
        this IApplicationBuilder app, string headerName, ForwardedHeadersOptions options, ILogger logger)
    {
        app.Use(async (context, next) =>
        {
            if (TrustedHopCountedAsClient(context, headerName, options) && ClaimWarningSlot(ref lastUncountedProxyWarningTimestamp))
            {
                logger.LogWarning(
                    "{Peer} was counted as the client although it is in the trusted networks and {Header} still names an earlier hop: a trusted proxy is counted as the client. If it is a proxy of yours, raise ForwardedHeaders:ForwardLimit by one for it; a client on a trusted network that sent the header itself raises this warning too.",
                    context.Connection.RemoteIpAddress, headerName);
            }

            await next(context);
        });
    }

    private static IApplicationBuilder UseIgnoredForwardedForWarning(this IApplicationBuilder app, string headerName, ILogger logger)
    {
        return app.Use(async (context, next) =>
        {
            if (ForwardedForWasIgnored(context, headerName) && ClaimWarningSlot(ref lastIgnoredWarningTimestamp))
            {
                logger.LogWarning(
                    "{Header} from {Peer} was ignored, so per-address limits count that peer. If it is your proxy, set ForwardedHeaders:Enabled and list it in TrustedNetworks.",
                    headerName, context.Connection.RemoteIpAddress);
            }

            await next(context);
        });
    }

    private static bool ClaimWarningSlot(ref long lastWarningTimestamp)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastWarningTimestamp);
        return (last == 0 || now - last >= (long)WarningInterval.TotalMilliseconds)
            && Interlocked.CompareExchange(ref lastWarningTimestamp, now, last) == last;
    }

    private static void AddProxy(ForwardedHeadersOptions options, string list, string entry) =>
        options.KnownProxies.Add(IPAddress.TryParse(entry, out var address) && !entry.Contains('/')
            ? address
            : throw Invalid(list, entry, "an IP address"));

    private static void AddNetwork(ForwardedHeadersOptions options, string list, string entry)
    {
        if (!entry.Contains('/') || !TryAddParsed(options.KnownIPNetworks, entry))
        {
            throw Invalid(list, entry, "a CIDR such as 10.0.0.0/8");
        }
    }

    private static bool TryAddParsed<T>(ICollection<T> list, string text) where T : IParsable<T>
    {
        if (!T.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        list.Add(value);
        return true;
    }

    private static InvalidOperationException Invalid(string list, string entry, string expected) =>
        new($"ForwardedHeaders:{list} entry '{entry}' is not {expected}; fix or remove it.");
}
