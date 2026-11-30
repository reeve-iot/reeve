using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DemoContentSeedRunsTests
{
    private static readonly DemoContentTarget Target = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ManageFavorites: true);

    [Fact]
    public async Task A_started_run_answers_queued_without_waiting_and_carries_its_target_to_the_handler()
    {
        var commands = Substitute.For<IClusterCommands>();
        ReadOnlyMemory<byte> sentPayload = default;
        commands
            .SendDurableAsync(Arg.Is(DemoContentSeedRuns.Kind), Arg.Is(DemoContentSeedRuns.Kind), Arg.Do<ReadOnlyMemory<byte>>(p => sentPayload = p), Arg.Is("reseed-1"), Arg.Any<CancellationToken>())
            .Returns(new DurableSendResult(DurableSendOutcome.Sent, 1, DurableCommandState.Pending));
        var runs = new DemoContentSeedRuns(commands, Options.Create(new ClusterOptions()), NullLogger<DemoContentSeedRuns>.Instance);

        var status = await runs.StartAsync("reseed-1", Target, CancellationToken.None);

        status.Should().Be(new DemoContentSeedStatusResponse("reseed-1", DemoContentSeedStates.Queued));
        await commands.DidNotReceiveWithAnyArgs().WaitAsync(default!, default!, default!, default, default);

        var seeder = Substitute.For<IDemoContentSeeder>();
        seeder.SeedAsync(Arg.Any<DemoContentTarget>(), Arg.Any<CancellationToken>()).Returns(DemoSeedResult.Seeded(4));
        var result = await HandlerOver(seeder).HandleAsync(new DurableCommand(1, DemoContentSeedRuns.Kind, DemoContentSeedRuns.Kind, "reseed-1", sentPayload), CancellationToken.None);

        await seeder.Received(1).SeedAsync(Arg.Is(Target), Arg.Any<CancellationToken>());
        DemoContentSeedRuns.ToStatus("reseed-1", Completed(result))
            .Should().Be(new DemoContentSeedStatusResponse("reseed-1", DemoContentSeedStates.Succeeded, "seeded", "Demo content is ready (4 devices).", 4));
    }

    [Fact]
    public async Task A_failed_seed_reads_back_as_failed_with_the_seeders_outcome_and_reason()
    {
        var seeder = Substitute.For<IDemoContentSeeder>();
        seeder.SeedAsync(Arg.Any<DemoContentTarget>(), Arg.Any<CancellationToken>())
            .Returns(DemoSeedResult.PreflightFailed("StorageClass '(cluster default)' not found on the cluster."));

        var result = await HandlerOver(seeder).HandleAsync(Command(), CancellationToken.None);
        var status = DemoContentSeedRuns.ToStatus("onboarding-1", Completed(result));

        status.State.Should().Be(DemoContentSeedStates.Failed);
        status.Outcome.Should().Be("preflightFailed");
        status.Detail.Should().Contain("StorageClass '(cluster default)' not found");
    }

    [Fact]
    public async Task An_audit_fault_does_not_fail_a_run_whose_content_was_written()
    {
        var seeder = Substitute.For<IDemoContentSeeder>();
        seeder.SeedAsync(Arg.Any<DemoContentTarget>(), Arg.Any<CancellationToken>()).Returns(DemoSeedResult.Seeded(2));
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("audit store down")));

        var result = await HandlerOver(seeder, audit).HandleAsync(Command(), CancellationToken.None);

        DemoContentSeedRuns.ToStatus("onboarding-1", Completed(result)).State.Should().Be(DemoContentSeedStates.Succeeded);
    }

    [Theory]
    [InlineData(DurableCommandState.Pending, DemoContentSeedStates.Queued)]
    [InlineData(DurableCommandState.Taken, DemoContentSeedStates.Running)]
    public void An_unfinished_run_reads_as_queued_until_an_owner_takes_it(DurableCommandState state, string expected)
    {
        var status = DemoContentSeedRuns.ToStatus("r", new DurableCommandResult(DurableCommandOutcome.Unfinished, 1, state, default, null));

        status.State.Should().Be(expected);
        status.Outcome.Should().BeNull();
    }

    [Theory]
    [InlineData(DurableCommandOutcome.Failed, "error")]
    [InlineData(DurableCommandOutcome.InDoubt, "interrupted")]
    [InlineData(DurableCommandOutcome.NoOwner, "notStarted")]
    public void A_run_that_ended_without_a_seed_result_is_failed_with_a_reason(DurableCommandOutcome outcome, string expected)
    {
        var status = DemoContentSeedRuns.ToStatus("r", new DurableCommandResult(outcome, 1, DurableCommandState.Done, default, "boom"));

        status.State.Should().Be(DemoContentSeedStates.Failed);
        status.Outcome.Should().Be(expected);
        status.Detail.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void An_unknown_run_reads_as_none()
    {
        DemoContentSeedRuns.ToStatus("r", new DurableCommandResult(DurableCommandOutcome.NotFound, 0, null, default, null))
            .State.Should().Be(DemoContentSeedStates.None);
    }

    private static DurableCommand Command() => new(
        1, DemoContentSeedRuns.Kind, DemoContentSeedRuns.Kind, "onboarding-1",
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Target, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

    private static DurableCommandResult Completed(ReadOnlyMemory<byte> result) =>
        new(DurableCommandOutcome.Completed, 1, DurableCommandState.Done, result, null);

    private static DemoContentSeedCommandHandler HandlerOver(IDemoContentSeeder seeder, IAuditWriter? audit = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => seeder);
        services.AddScoped(_ => audit ?? Substitute.For<IAuditWriter>());
        return new DemoContentSeedCommandHandler(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DemoContentSeedCommandHandler>.Instance);
    }
}
