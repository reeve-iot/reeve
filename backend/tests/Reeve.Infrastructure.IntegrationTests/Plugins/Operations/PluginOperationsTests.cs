using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Operations;

[Collection("InfrastructureIntegration")]
public sealed class PluginOperationsTests : IAsyncLifetime
{
    private const string TypeId = "acme.matter";

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 1, 12, 30, 0, TimeSpan.Zero));
    private readonly string database = Guid.NewGuid().ToString("n");
    private ServiceProvider services = null!;
    private PluginOperations operations = null!;

    public async ValueTask InitializeAsync()
    {
        await (await TestDbContextFactory.CreateAsync(database)).DisposeAsync();
        services = new ServiceCollection()
            .AddScoped(_ => TestDbContextFactory.Create(database, ensureFresh: false))
            .BuildServiceProvider();
        operations = new PluginOperations(
            services.GetRequiredService<IServiceScopeFactory>(), new FakeBackendReplicas("replica-a"), time,
            new Reeve.Infrastructure.Authentication.SystemClock(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.PluginsOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginOperations>.Instance);
    }

    public ValueTask DisposeAsync() => services.DisposeAsync();

    [Fact]
    public async Task A_second_operation_of_a_type_is_refused_while_the_first_is_open()
    {
        await BeginAsync(TypeId);

        var second = () => BeginAsync(TypeId, PluginOperationKind.Uninstall);

        (await second.Should().ThrowAsync<PluginOperationRunningException>())
            .Which.Should().Match<PluginOperationRunningException>(refusal =>
                refusal.Reason == PluginInstallFailedException.InstallInProgressReason
                && refusal.Message == "An install of this plugin is running (started at 2026-12-01 12:30 UTC). Wait until it ends.");
        (await BeginAsync("acme.zwave")).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Two_requests_at_the_same_moment_leave_one_open_operation()
    {
        var attempts = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => TryBeginAsync(TypeId)));

        attempts.Count(began => began).Should().Be(1);
        (await OpenAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_type_is_free_again_once_its_operation_ended()
    {
        var first = await BeginAsync(TypeId);
        await operations.FailAsync(first, "pool_refused", "The pool refused the build.", TestContext.Current.CancellationToken);

        var second = await BeginAsync(TypeId);

        (await OpenAsync()).Should().Equal(second);
    }

    [Fact]
    public async Task A_closed_operation_takes_no_further_change()
    {
        var operation = await BeginAsync(TypeId);
        await operations.FailAsync(operation, "interrupted", "The server restarted.", TestContext.Current.CancellationToken);

        var enterPool = () => operations.EnterPoolAsync(operation, TestContext.Current.CancellationToken);

        await enterPool.Should().ThrowAsync<PluginOperationEndedException>();
        (await LatestAsync(TypeId)).ReasonCode.Should().Be("interrupted");
    }

    [Fact]
    public async Task A_change_saved_with_other_rows_fails_when_the_operation_was_closed_meanwhile()
    {
        var operation = await BeginAsync(TypeId);
        await using var installer = TestDbContextFactory.Create(database, ensureFresh: false);
        var tracked = await installer.PluginOperations.SingleAsync(row => row.Id == operation, TestContext.Current.CancellationToken);
        await operations.FailAsync(operation, "interrupted", "The server restarted.", TestContext.Current.CancellationToken);

        tracked.EnterPool(time.GetUtcNow());
        var commit = () => installer.SaveChangesAsync(TestContext.Current.CancellationToken);

        await commit.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    [Fact]
    public async Task An_abandon_request_is_recorded_on_the_open_operation_that_owns_the_update()
    {
        var intentId = Guid.NewGuid();
        var operation = await BeginAsync(TypeId);
        await using (var db = TestDbContextFactory.Create(database, ensureFresh: false))
        {
            var row = await db.PluginOperations.SingleAsync(entry => entry.Id == operation, TestContext.Current.CancellationToken);
            row.EnterPool(time.GetUtcNow());
            row.StartContainerUpdate(
                new PluginOperationCandidate("2.0.0", default, null, null, null, [], [], [], null), [intentId], time.GetUtcNow());
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await operations.RequestAbandonAsync(intentId, TestContext.Current.CancellationToken);
        await operations.RequestAbandonAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);

        var open = (await operations.OpenAsync(TestContext.Current.CancellationToken)).Should().ContainSingle().Subject;
        open.Phase.Should().Be(PluginOperationPhase.UpdatingContainers);
        open.WorkloadUpdateIntentId.Should().Be(intentId);
        open.AbandonRequestedUtc.Should().NotBeNull();
        open.Candidate!.Version.Should().Be("2.0.0");
    }

    [Fact]
    public async Task The_latest_operation_of_each_type_is_listed_and_old_ones_are_deleted()
    {
        for (var run = 0; run < 8; run++)
        {
            await operations.DoneAsync(await BeginAsync(TypeId), TestContext.Current.CancellationToken);
            time.Advance(TimeSpan.FromMinutes(1));
        }

        var newest = await BeginAsync(TypeId);
        var other = await BeginAsync("acme.zwave");

        (await operations.LatestPerTypeAsync(TestContext.Current.CancellationToken)).Select(row => row.Id)
            .Should().BeEquivalentTo([newest, other]);
        await using var db = TestDbContextFactory.Create(database, ensureFresh: false);
        (await db.PluginOperations.CountAsync(row => row.PluginTypeId == TypeId, TestContext.Current.CancellationToken))
            .Should().Be(6);
    }

    private async Task<Guid> BeginAsync(string typeId, PluginOperationKind kind = PluginOperationKind.Install) =>
        (await operations.BeginAsync(
            new PluginOperationStart(kind, typeId, null, null, "1.0.0", Guid.NewGuid()), TestContext.Current.CancellationToken)).Id;

    private async Task<bool> TryBeginAsync(string typeId)
    {
        try
        {
            await BeginAsync(typeId);
            return true;
        }
        catch (PluginOperationRunningException)
        {
            return false;
        }
    }

    private async Task<IEnumerable<Guid>> OpenAsync() =>
        (await operations.OpenAsync(TestContext.Current.CancellationToken)).Select(row => row.Id);

    private async Task<Reeve.Domain.Entities.PluginOperation> LatestAsync(string typeId) =>
        (await operations.LatestPerTypeAsync(TestContext.Current.CancellationToken)).Single(row => row.PluginTypeId == typeId);
}
