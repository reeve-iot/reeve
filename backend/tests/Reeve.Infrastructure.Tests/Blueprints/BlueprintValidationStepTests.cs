using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Blueprints;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintValidationStepTests
{
    private readonly IBlueprintRepositoryService blueprints = Substitute.For<IBlueprintRepositoryService>();
    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public async Task A_run_validates_every_installation_once()
    {
        (await new BlueprintValidationStep(db, blueprints).RunAsync(CancellationToken.None)).Should().BeOfType<StepOutcome.Done>();

        await blueprints.ReceivedWithAnyArgs(1).ValidateAllInstallationsAsync(default, default, default);
    }

    [Fact]
    public async Task A_failed_validation_fails_the_step()
    {
        blueprints.ValidateAllInstallationsAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("validation failed"));

        var run = () => new BlueprintValidationStep(db, blueprints).RunAsync(CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("validation failed");
    }
}
