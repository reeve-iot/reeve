using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.OrleansStore;
using Xunit;

namespace Reeve.Infrastructure.Tests.OrleansStore;

public sealed class OrleansDatabaseOptionsStartupTests
{
    private const string Primary = "Host=db;Port=5432;Database=reeve;Username=reeve;Password=p";
    private const string Orleans = "Host=db;Port=5432;Database=reeve_orleans;Username=reeve_orleans;Password=p";

    private static ServiceProvider Provider(string? primary, string? orleans)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:PrimaryDatabase"] = primary,
            ["ConnectionStrings:Orleans"] = orleans,
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddOrleansStore();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_missing_connection_string_is_refused_with_the_operator_text(string? orleans)
    {
        using var provider = Provider(Primary, orleans);

        var start = () => StartupOptionsValidation.ValidateAsync(provider);

        (await start.Should().ThrowAsync<Exception>())
            .Which.ToString().Should().Contain("ConnectionStrings:Orleans is required")
            .And.Contain("CREATE ROLE")
            .And.Contain("CREATE DATABASE")
            .And.Contain("never in the application database");
    }

    [Fact]
    public async Task A_connection_without_a_password_is_refused_and_never_borrows_the_application_password()
    {
        using var provider = Provider(Primary, "Host=db;Port=5432;Database=reeve_orleans;Username=reeve_orleans");

        var start = () => StartupOptionsValidation.ValidateAsync(provider);

        (await start.Should().ThrowAsync<Exception>())
            .Which.ToString().Should().Contain("Orleans:Password is not set").And.Contain("never borrows");
    }

    [Fact]
    public async Task The_application_database_is_refused()
    {
        using var provider = Provider(Primary, Primary.Replace("Password=p", "Password=other", StringComparison.Ordinal));

        var start = () => StartupOptionsValidation.ValidateAsync(provider);

        (await start.Should().ThrowAsync<Exception>())
            .Which.ToString().Should().Contain("names the application database");
    }

    [Fact]
    public async Task A_database_of_its_own_is_accepted()
    {
        using var provider = Provider(Primary, Orleans);

        await StartupOptionsValidation.ValidateAsync(provider);

        provider.GetRequiredService<IOptions<OrleansDatabaseOptions>>().Value.ConnectionString.Should().Be(Orleans);
    }

    [Fact]
    public void Nothing_falls_back_to_the_application_connection_string()
    {
        using var provider = Provider(Primary, null);

        var read = () => provider.GetRequiredService<IOptions<OrleansDatabaseOptions>>().Value;

        read.Should().Throw<OptionsValidationException>();
    }
}
