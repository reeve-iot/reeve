using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Repairs;

namespace Reeve.Tests.Shared;

internal static class TestPluginSignIn
{
    public static PluginOAuthClientTokenStore Tokens() =>
        new(Substitute.For<IServiceScopeFactory>(), DataProtectionProvider.Create("plugin-sign-in-tests"), new KnownSecretRegistry());

    public static OAuthReauthAlert Alert(IPluginIssueRegistryFactory? registries = null) =>
        new(registries ?? Substitute.For<IPluginIssueRegistryFactory>(), NullLogger<OAuthReauthAlert>.Instance);
}
