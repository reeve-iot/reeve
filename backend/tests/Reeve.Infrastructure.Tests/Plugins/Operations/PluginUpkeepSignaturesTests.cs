using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.Tests.Plugins.Operations;

public sealed class PluginUpkeepSignaturesTests : IDisposable
{
    private static readonly string FirstPublisher = Convert.ToBase64String(Enumerable.Repeat((byte)1, 1952).ToArray());
    private static readonly string SecondPublisher = Convert.ToBase64String(Enumerable.Repeat((byte)2, 1952).ToArray());

    private readonly Dictionary<(string, string), string> settings = [];
    private readonly IInstalledSignatureRevalidator revalidator = Substitute.For<IInstalledSignatureRevalidator>();
    private readonly FakeTimeProvider time = new();
    private readonly ServiceProvider services;
    private TrustedKeysConfig trusted = Trusting(FirstPublisher);

    public PluginUpkeepSignaturesTests()
    {
        var store = Substitute.For<IRuntimeSettingsStore>();
        store.GetAsync<string>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => settings.GetValueOrDefault((call.ArgAt<string>(0), call.ArgAt<string>(1))));
        store.SetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                settings[(call.ArgAt<string>(0), call.ArgAt<string>(1))] = call.ArgAt<string>(2);
                return Task.CompletedTask;
            });
        services = new ServiceCollection().AddSingleton(store).AddSingleton(revalidator).BuildServiceProvider();
    }

    public void Dispose() => services.Dispose();

    [Fact]
    public async Task Each_list_of_keys_is_checked_once_also_by_the_next_holder_and_a_new_note_is_no_change()
    {
        await Signatures().CheckAsync(TestContext.Current.CancellationToken);
        await Signatures().CheckAsync(TestContext.Current.CancellationToken);
        trusted = new TrustedKeysConfig([new TrustedKeyEntry(FirstPublisher, "reeve", "a new note")], []);
        await Signatures().CheckAsync(TestContext.Current.CancellationToken);
        Checks().Should().Be(1);

        trusted = new TrustedKeysConfig(trusted.Trusted, [SecondPublisher]);
        await Signatures().CheckAsync(TestContext.Current.CancellationToken);

        Checks().Should().Be(2);
    }

    [Fact]
    public async Task A_failed_check_is_repeated_at_the_next_pass()
    {
        revalidator.RevalidateAsync(Arg.Any<TrustedKeysConfig>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<RevalidatedSignatures>(new IOException("database")), Task.FromResult(new RevalidatedSignatures(1, 0)));
        var signatures = Signatures();

        await signatures.Invoking(s => s.CheckAsync(CancellationToken.None)).Should().ThrowAsync<IOException>();
        await signatures.CheckAsync(TestContext.Current.CancellationToken);
        await signatures.CheckAsync(TestContext.Current.CancellationToken);

        Checks().Should().Be(2);
    }

    [Fact]
    public async Task A_list_with_builds_that_could_not_be_opened_is_repeated_later_and_a_changed_list_at_once()
    {
        revalidator.RevalidateAsync(Arg.Any<TrustedKeysConfig>(), Arg.Any<CancellationToken>()).Returns(new RevalidatedSignatures(0, 1));
        var signatures = Signatures();

        await signatures.CheckAsync(TestContext.Current.CancellationToken);
        await signatures.CheckAsync(TestContext.Current.CancellationToken);
        Checks().Should().Be(1);

        time.Advance(PluginUpkeepSignatures.RetryUnopenedAfter);
        await signatures.CheckAsync(TestContext.Current.CancellationToken);
        Checks().Should().Be(2);

        trusted = Trusting(SecondPublisher);
        await signatures.CheckAsync(TestContext.Current.CancellationToken);
        Checks().Should().Be(3);
    }

    private static TrustedKeysConfig Trusting(string publisher) => new([new TrustedKeyEntry(publisher, "reeve", null)], []);

    private int Checks() => revalidator.ReceivedCalls().Count();

    private PluginUpkeepSignatures Signatures()
    {
        var source = Substitute.For<ITrustedKeysSource>();
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => trusted);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        return new PluginUpkeepSignatures(
            scopes, source, new RuntimeSettingsTrustedKeysRevalidationLedger(scopes), time, NullLogger<PluginUpkeepSignatures>.Instance);
    }
}
