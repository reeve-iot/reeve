using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.DemoContent;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.DemoContent;

public sealed class DemoContentRunnerTests
{
    private readonly IDemoContentSeeder seeder = Substitute.For<IDemoContentSeeder>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();

    [Fact]
    public async Task A_run_seeds_its_target_and_audits_the_outcome_for_the_person_who_started_it()
    {
        var target = DemoContentGrainRig.Target;
        seeder.SeedAsync(target, Arg.Any<CancellationToken>()).Returns(DemoSeedResult.Seeded(4));

        var result = await Runner().RunAsync(Guid.NewGuid(), target, CancellationToken.None);

        result.Should().Be(DemoSeedResult.Seeded(4));
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry =>
                entry.Action == "home.demo-content.seeded" && entry.EntityId == target.HomeId && entry.ActorUserId == target.OwnerUserId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_audit_fault_does_not_fail_a_run_whose_content_was_written()
    {
        seeder.SeedAsync(Arg.Any<DemoContentTarget>(), Arg.Any<CancellationToken>()).Returns(DemoSeedResult.Seeded(2));
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("audit store down")));

        var result = await Runner().RunAsync(Guid.NewGuid(), DemoContentGrainRig.Target, CancellationToken.None);

        result.Should().Be(DemoSeedResult.Seeded(2));
    }

    private DemoContentRunner Runner() => new(seeder, audit, NullLogger<DemoContentRunner>.Instance);
}
