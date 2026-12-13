namespace Reeve.Infrastructure.Security;

internal static class EgressDenialReason
{
    public static string Describe(string reason) => reason switch
    {
        nameof(SsrfBlockReason.BlockedPrivateIp) => "the address is private, loopback or link-local and is not on the private-host list",
        nameof(SsrfBlockReason.HostNotAllowlisted) => "the host is not on the egress allowlist",
        nameof(SsrfBlockReason.DnsUnresolvable) => "the host name could not be resolved",
        nameof(SsrfBlockReason.NonHttpScheme) => "only http and https are allowed",
        nameof(SsrfBlockReason.EmbeddedCredentials) => "the URL embeds credentials",
        nameof(SsrfBlockReason.NotAbsoluteUri) => "the URL is not absolute",
        Reeve.Infrastructure.Plugins.PluginHttpCallSink.PluginHostNotAllowlistedReason => "the host is not in the plugin's granted network allowlist",
        Reeve.Egress.EgressDestinationRefusedException.HostNotAllowedReason => "the host is not on Repositories:AllowedHosts",
        Reeve.Egress.EgressDestinationRefusedException.RedirectNotAllowedReason => "a repository redirected to a host that is not on Repositories:AllowedHosts",
        _ => "the egress guard refused it",
    };
}
