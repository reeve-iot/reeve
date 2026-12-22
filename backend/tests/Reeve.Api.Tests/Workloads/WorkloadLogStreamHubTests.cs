using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadLogStreamHubTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private readonly IWorkloadInstanceRepository repository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadProviderRegistry providerRegistry = Substitute.For<IWorkloadProviderRegistry>();

    private WorkloadLogStreamHub CreateHub(string? userId = "11111111-1111-1111-1111-111111111111")
    {
        var hub = new WorkloadLogStreamHub(repository, providerRegistry, NullLogger<WorkloadLogStreamHub>.Instance);
        var context = Substitute.For<HubCallerContext>();
        context.UserIdentifier.Returns(userId);
        hub.Context = context;
        return hub;
    }

    private static WorkloadInstance DeployedInstance(Guid id)
    {
        var instance = WorkloadInstance.Create(id, Guid.NewGuid(), "acme.zwave", "controller", Now);
        instance.SetProvider(KubernetesProvider.Id, Now);
        return instance;
    }

    private static WorkloadLogs LogsOf(params string[] lines)
        => new() { Lines = lines.Select(t => WorkloadLogLine.Line(t)).ToArray() };

    [Fact]
    public void Hub_is_gated_on_the_integrations_manage_policy()
    {
        var policies = typeof(WorkloadLogStreamHub)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy)
            .ToList();

        policies.Should().ContainSingle().Which.Should().Be(PermissionCodes.IntegrationsManage);
    }

    [Fact]
    public async Task Unauthenticated_caller_is_rejected()
    {
        var hub = CreateHub(userId: null);

        var act = async () =>
        {
            await foreach (var _ in hub.StreamLogs(Guid.NewGuid().ToString(), tailLines: null, CancellationToken.None))
            {
            }
        };

        await act.Should().ThrowAsync<HubException>();
    }

    [Fact]
    public async Task Unknown_instance_is_rejected()
    {
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((WorkloadInstance?)null);
        var hub = CreateHub();

        var act = async () =>
        {
            await foreach (var _ in hub.StreamLogs(Guid.NewGuid().ToString(), tailLines: null, CancellationToken.None))
            {
            }
        };

        await act.Should().ThrowAsync<HubException>();
    }

    [Fact]
    public async Task Authorized_caller_streams_the_instances_recent_log_lines_through_the_provider_seam()
    {
        var id = Guid.NewGuid();
        repository.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(DeployedInstance(id));

        var provider = Substitute.For<IWorkloadProvider>();
        provider
            .GetRecentLogsAsync(Arg.Any<WorkloadRef>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(LogsOf("boot 1", "boot 2"));
        providerRegistry.TryResolve(KubernetesProvider.Id).Returns(provider);

        var hub = CreateHub();
        using var cts = new CancellationTokenSource();

        var collected = new List<string>();
        await foreach (var line in hub.StreamLogs(id.ToString(), tailLines: 100, cts.Token))
        {
            collected.Add(line.Text);
            if (collected.Count >= 2)
            {
                cts.Cancel();
            }
        }

        collected.Should().Equal("boot 1", "boot 2");
    }

    [Fact]
    public async Task Replica_stream_reads_the_chosen_replica_and_the_plain_stream_names_none()
    {
        var id = Guid.NewGuid();
        repository.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(DeployedInstance(id));
        var provider = Substitute.For<IWorkloadProvider>();
        provider
            .GetRecentLogsAsync(Arg.Any<WorkloadRef>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call => LogsOf($"from {call.ArgAt<string?>(3) ?? "any"}"));
        providerRegistry.TryResolve(KubernetesProvider.Id).Returns(provider);
        var hub = CreateHub();

        (await FirstLine(token => hub.StreamReplicaLogs(id.ToString(), "pool-b", tailLines: 10, token))).Should().Be("from pool-b");
        (await FirstLine(token => hub.StreamLogs(id.ToString(), tailLines: 10, token))).Should().Be("from any");
    }

    private static async Task<string?> FirstLine(Func<CancellationToken, IAsyncEnumerable<WorkloadLogLineDto>> stream)
    {
        using var cts = new CancellationTokenSource();
        string? first = null;
        await foreach (var line in stream(cts.Token).WithCancellation(cts.Token))
        {
            first ??= line.Text;
            cts.Cancel();
        }

        return first;
    }

    [Fact]
    public async Task No_registered_provider_yields_an_empty_stream()
    {
        var id = Guid.NewGuid();
        repository.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(DeployedInstance(id));
        providerRegistry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns((IWorkloadProvider?)null);
        var hub = CreateHub();

        var collected = new List<WorkloadLogLineDto>();
        await foreach (var line in hub.StreamLogs(id.ToString(), tailLines: null, CancellationToken.None))
        {
            collected.Add(line);
        }

        collected.Should().BeEmpty();
    }

    [Fact]
    public async Task Live_tail_emits_a_pushed_line_that_extends_the_recent_batch_exactly_once()
    {
        var provider = Substitute.For<IWorkloadProvider>();
        provider
            .GetRecentLogsAsync(Arg.Any<WorkloadRef>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(LogsOf("a"), LogsOf("a", "b"));

        using var cts = new CancellationTokenSource();
        var reference = WorkloadRef.FromInstance(DeployedInstance(Guid.NewGuid()));

        var collected = new List<string>();
        await foreach (var line in WorkloadLogStreamHub.StreamProviderLogsAsync(
            provider, reference, replica: null, tailLines: 100, pollInterval: TimeSpan.Zero, NullLogger.Instance, cts.Token))
        {
            collected.Add(line.Text);
            if (collected.Contains("b"))
            {
                cts.Cancel();
            }
        }

        collected.Should().Equal("a", "b");
        collected.Count(x => x == "b").Should().Be(1);
    }

    [Fact]
    public async Task Live_tail_keeps_streaming_after_a_transient_provider_throw_and_still_emits_a_later_line()
    {
        var provider = Substitute.For<IWorkloadProvider>();
        provider
            .GetRecentLogsAsync(Arg.Any<WorkloadRef>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => LogsOf("a"),
                _ => throw new InvalidOperationException("transient provider blip"),
                _ => LogsOf("a", "b"));

        using var cts = new CancellationTokenSource();
        var reference = WorkloadRef.FromInstance(DeployedInstance(Guid.NewGuid()));

        var collected = new List<string>();
        await foreach (var line in WorkloadLogStreamHub.StreamProviderLogsAsync(
            provider, reference, replica: null, tailLines: 100, pollInterval: TimeSpan.Zero, NullLogger.Instance, cts.Token))
        {
            collected.Add(line.Text);
            if (collected.Contains("b"))
            {
                cts.Cancel();
            }
        }

        collected.Should().Equal("a", "b");
    }

    [Fact]
    public async Task Live_tail_does_not_repeat_the_tail_after_a_poll_the_provider_answered_empty()
    {
        var provider = Substitute.For<IWorkloadProvider>();
        provider
            .GetRecentLogsAsync(Arg.Any<WorkloadRef>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(LogsOf("a", "b"), LogsOf(), LogsOf("a", "b", "c"));

        using var cts = new CancellationTokenSource();
        var reference = WorkloadRef.FromInstance(DeployedInstance(Guid.NewGuid()));

        var collected = new List<string>();
        await foreach (var line in WorkloadLogStreamHub.StreamProviderLogsAsync(
            provider, reference, replica: null, tailLines: 100, pollInterval: TimeSpan.Zero, NullLogger.Instance, cts.Token))
        {
            collected.Add(line.Text);
            if (collected.Contains("c"))
            {
                cts.Cancel();
            }
        }

        collected.Should().Equal("a", "b", "c");
    }

    private static WorkloadLogs Timed(int from, int to)
        => new() { Lines = Enumerable.Range(from, to - from + 1).Select(i => WorkloadLogLine.Line("same", Now.AddSeconds(i))).ToArray() };

    private static async Task<List<WorkloadLogLineDto>> Collect(IWorkloadProvider provider, int tailLines, int count)
    {
        using var cts = new CancellationTokenSource();
        var reference = WorkloadRef.FromInstance(DeployedInstance(Guid.NewGuid()));
        var collected = new List<WorkloadLogLineDto>();
        await foreach (var line in WorkloadLogStreamHub.StreamProviderLogsAsync(
            provider, reference, replica: null, tailLines, pollInterval: TimeSpan.Zero, NullLogger.Instance, cts.Token))
        {
            collected.Add(line);
            if (collected.Count >= count)
            {
                cts.Cancel();
            }
        }

        return collected;
    }

    [Fact]
    public async Task Live_tail_asks_the_provider_for_one_line_more_than_it_shows()
    {
        var provider = Substitute.For<IWorkloadProvider>();
        provider
            .GetRecentLogsAsync(Arg.Any<WorkloadRef>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Timed(1, 2), Timed(1, 3));

        await Collect(provider, tailLines: 5, count: 3);

        await provider.Received().GetRecentLogsAsync(Arg.Any<WorkloadRef>(), 6, false, null, Arg.Any<CancellationToken>());
        await provider.DidNotReceive().GetRecentLogsAsync(Arg.Any<WorkloadRef>(), 5, Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Live_tail_does_not_freeze_on_repeated_identical_lines()
    {
        var provider = Substitute.For<IWorkloadProvider>();
        provider
            .GetRecentLogsAsync(Arg.Any<WorkloadRef>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Timed(1, 3), Timed(2, 4), Timed(3, 5));

        var collected = await Collect(provider, tailLines: 10, count: 5);

        collected.Select(l => l.AtUtc!.Value.ToUnixTimeSeconds()).Should().Equal(1, 2, 3, 4, 5);
        collected.Should().NotBeEmpty().And.OnlyContain(l => !l.IsGapMarker);
    }

    [Fact]
    public async Task Live_tail_puts_exactly_one_gap_marker_first_when_a_burst_exceeds_the_tail()
    {
        var provider = Substitute.For<IWorkloadProvider>();
        provider
            .GetRecentLogsAsync(Arg.Any<WorkloadRef>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Timed(1, 3), Timed(10, 14), Timed(10, 15));

        var collected = await Collect(provider, tailLines: 4, count: 3 + 1 + 4 + 1);

        collected.Select(l => l.IsGapMarker).Should().Equal(
            false, false, false,
            true, false, false, false, false,
            false);
        collected[3].Text.Should().Be(WorkloadLogTail.GapMarkerText);
        collected.Count(l => l.IsGapMarker).Should().Be(1);
    }

    [Fact]
    public async Task First_read_shows_the_newest_lines_without_a_gap_marker()
    {
        var provider = Substitute.For<IWorkloadProvider>();
        provider
            .GetRecentLogsAsync(Arg.Any<WorkloadRef>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Timed(1, 5));

        var collected = await Collect(provider, tailLines: 4, count: 4);

        collected.Select(l => l.AtUtc!.Value.ToUnixTimeSeconds()).Should().Equal(2, 3, 4, 5);
        collected.Should().NotBeEmpty().And.OnlyContain(l => !l.IsGapMarker);
    }
}
