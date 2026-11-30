using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.DependencyInjection;

namespace Reeve.Infrastructure.Tests.Authorization;

public sealed class AuthorizationCacheRegistrationTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    private static IServiceProvider BuildValidatedProvider(params (string Key, string Value)[] values)
    {
        var services = new ServiceCollection();
        services.AddAuthorizationCaches(Config(values));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task A_bound_longer_than_five_minutes_refuses_to_start()
    {
        var sp = BuildValidatedProvider(("Authorization:Cache:AccessContextTtl", "01:00:00"));

        var act = () => StartupOptionsValidation.ValidateAsync(sp);

        await act.Should().ThrowAsync<OptionsValidationException>();
    }

    [Fact]
    public async Task A_zero_bound_refuses_to_start()
    {
        var sp = BuildValidatedProvider(("Authorization:Cache:AccessContextTtl", "00:00:00"));

        var act = () => StartupOptionsValidation.ValidateAsync(sp);

        await act.Should().ThrowAsync<OptionsValidationException>();
    }
}
