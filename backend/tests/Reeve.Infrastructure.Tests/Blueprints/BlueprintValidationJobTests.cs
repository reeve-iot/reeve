using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Blueprints;
using Reeve.Cluster;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintValidationJobTests
{
    private readonly CountingTime time = new();
    private readonly IBlueprintRepositoryService repo = Substitute.For<IBlueprintRepositoryService>();
    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private BlueprintValidationJob Job()
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ReeveDbContext)).Returns(db);
        provider.GetService(typeof(IBlueprintRepositoryService)).Returns(repo);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(scope);
        return new BlueprintValidationJob(factory, Options.Create(new BlueprintsOptions()), time, NullLogger<BlueprintValidationJob>.Instance);
    }

    private int Validations => repo.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IBlueprintRepositoryService.ValidateAllInstallationsAsync));

    [Fact]
    public async Task While_owned_the_pass_waits_for_the_scheduled_hour_then_runs_daily_and_stops_with_the_tenure()
    {
        var run = new OwnedJobRun<BlueprintValidationJob>(Job(), time, BlueprintValidationJob.Key);
        await CountingTime.UntilAsync(() => time.Timers >= 1, "the first wait is registered");
        time.Advance(TimeSpan.FromHours(2));
        time.Fired.Should().Be(0, "the first wait is longer than two hours");
        Validations.Should().Be(0, "the first pass waits for the scheduled hour, not for the start of the tenure");

        time.Advance(TimeSpan.FromHours(1));
        await CountingTime.UntilAsync(() => Validations == 1, "the scheduled hour came");
        await CountingTime.UntilAsync(() => time.Timers >= 2, "the next day's wait is registered");
        time.Advance(TimeSpan.FromDays(1));
        await CountingTime.UntilAsync(() => Validations == 2, "the next day's pass ran");

        await run.LoseAsync();
        time.Advance(TimeSpan.FromDays(3));

        Validations.Should().Be(2, "no pass starts once the tenure ended");
    }

    [Fact]
    public async Task A_refused_tenure_check_validates_nothing()
    {
        var context = new TestOwnedContext(BlueprintValidationJob.Key);
        context.Revoke();

        var pass = () => Job().RunValidationPassAsync(context, CancellationToken.None);

        await pass.Should().ThrowAsync<OwnershipLostException>();
        Validations.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_validation_is_reported_and_does_not_end_the_loop()
    {
        repo.ValidateAllInstallationsAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("validation failed"));

        var pass = () => Job().RunValidationPassAsync(new TestOwnedContext(BlueprintValidationJob.Key), CancellationToken.None);

        await pass.Should().NotThrowAsync();
        Validations.Should().Be(1);
    }

    [Fact]
    public async Task A_timeout_inside_the_validation_is_a_failed_pass_not_the_tenure_ending()
    {
        repo.ValidateAllInstallationsAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new TaskCanceledException("the request timed out"));

        var pass = () => Job().RunValidationPassAsync(new TestOwnedContext(BlueprintValidationJob.Key), CancellationToken.None);

        await pass.Should().NotThrowAsync();
    }
}
