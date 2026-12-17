using System.Text.Json;
using AwesomeAssertions;
using Reeve.Api;
using Reeve.Cluster;

namespace Reeve.Api.Tests;

public sealed class ClusterSkipCommandTests
{
    private static readonly string[] Open = ["--cluster-skip", "open", "--type", "device", "--from", "42", "--reason", "poisoned row", "--by", "ops"];
    private static readonly string[] Close = ["--cluster-skip", "close", "--id", "7", "--by", "ops"];
    private static readonly string[] List = ["--cluster-skip", "list"];

    [Fact]
    public async Task Open_passes_the_request_through_and_prints_the_id()
    {
        var skips = new FakeChangeSkip { OpenResult = new SkipOpenResult.Opened(9) };

        var (exitCode, output, _) = await RunAsync(Open, skips);

        exitCode.Should().Be(0);
        skips.OpenRequests.Should().ContainSingle().Which.Should().Be(new SkipRequest("device", 42, "poisoned row", "ops"));
        output.Should().Contain("9");
    }

    [Fact]
    public async Task Open_accepts_its_flags_in_any_order()
    {
        var skips = new FakeChangeSkip();
        string[] reordered = ["--cluster-skip", "open", "--by", "ops", "--reason", "r", "--from", "5", "--type", "device"];

        var (exitCode, _, _) = await RunAsync(reordered, skips);

        exitCode.Should().Be(0);
        skips.OpenRequests.Should().ContainSingle().Which.Should().Be(new SkipRequest("device", 5, "r", "ops"));
    }

    [Fact]
    public async Task A_refused_open_exits_2_and_reports_the_acknowledged_seq()
    {
        var skips = new FakeChangeSkip { OpenResult = new SkipOpenResult.Refused(77) };

        var (exitCode, output, _) = await RunAsync(Open, skips);

        exitCode.Should().Be(2);
        output.Should().Contain("77");
    }

    [Fact]
    public async Task A_standby_wait_cancellation_exits_1_with_a_timeout_refusal()
    {
        var skips = new FakeChangeSkip { WaitForOpenCancellation = true };
        using var cancellation = new CancellationTokenSource();
        using var output = new StringWriter();
        using var error = new StringWriter();

        var command = ClusterSkipCommand.RunAsync(Open, () => skips, () => new FakeClusterStatus(), output, error, cancellation.Token);
        await skips.OpenStarted.Task;
        cancellation.Cancel();
        var exitCode = await command;

        exitCode.Should().Be(1);
        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("timed out while waiting for the standby");
    }

    [Fact]
    public async Task Close_passes_the_id_and_the_operator_and_prints_the_repair_seq()
    {
        var skips = new FakeChangeSkip { CloseResult = 1234 };

        var (exitCode, output, _) = await RunAsync(Close, skips);

        exitCode.Should().Be(0);
        skips.CloseCalls.Should().ContainSingle().Which.Should().Be((7L, "ops"));
        output.Should().Contain("1234");
    }

    public static TheoryData<string> MalformedCommands() => new()
    {
        "--cluster-skip",
        "--cluster-skip list --by ops",
        "--cluster-skip list extra",
        "--cluster-skip other",
        "--cluster-skip open",
        "--cluster-skip open --from 42 --reason r --by ops",
        "--cluster-skip open --type device --reason r --by ops",
        "--cluster-skip open --type device --from 42 --by ops",
        "--cluster-skip open --type device --from 42 --reason r",
        "--cluster-skip open --type device --from abc --reason r --by ops",
        "--cluster-skip open --type device --from 0 --reason r --by ops",
        "--cluster-skip open --type device --from 42 --reason r --by ops --extra x",
        "--cluster-skip open --type device --type device --from 42 --reason r --by ops",
        "--cluster-skip open --type device --from 42 --reason --by ops",
        "--cluster-skip close",
        "--cluster-skip close --by ops",
        "--cluster-skip close --id 7",
        "--cluster-skip close --id abc --by ops",
        "--cluster-skip close --id -3 --by ops",
    };

    [Theory]
    [MemberData(nameof(MalformedCommands))]
    public async Task A_malformed_command_exits_1_and_calls_nothing(string command)
    {
        var skips = new FakeChangeSkip();
        var args = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var (exitCode, output, error) = await RunAsync(args, skips);

        exitCode.Should().Be(1);
        output.Should().BeEmpty();
        error.Should().NotBeEmpty();
        skips.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failing_library_exits_1(bool open)
    {
        var skips = new FakeChangeSkip { Failure = new KeyNotFoundException("no such skip") };

        var (exitCode, _, error) = await RunAsync(open ? Open : Close, skips);

        exitCode.Should().Be(1);
        error.Should().Contain("no such skip");
    }

    [Fact]
    public async Task A_service_that_cannot_be_resolved_exits_1()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await ClusterSkipCommand.RunAsync(
            Open, () => throw new InvalidOperationException("not registered"), () => new FakeClusterStatus(), output, error);

        exitCode.Should().Be(1);
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(string[] args, FakeChangeSkip skips)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await ClusterSkipCommand.RunAsync(args, () => skips, () => new FakeClusterStatus(), output, error);
        return (exitCode, output.ToString(), error.ToString());
    }

    private static async Task<(int ExitCode, string Output, string Error)> ListAsync(FakeClusterStatus status, CancellationToken cancellationToken = default)
    {
        var skips = new FakeChangeSkip();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await ClusterSkipCommand.RunAsync(List, () => skips, () => status, output, error, cancellationToken);
        skips.Calls.Should().Be(0, "list reads the status registry and changes nothing");
        return (exitCode, output.ToString(), error.ToString());
    }

    private static string Skip(long id, string reason = "poisoned row") =>
        $$"""{"id":{{id}},"aggregateType":"device","fromSeq":42,"reason":"{{reason}}","openedBy":"ops","openedAt":"2026-11-02T10:00:00+00:00"}""";

    private static ClusterMemberStatus Member(string id, double ageSeconds, string? skipsValues, string sectionName = "skips", string state = "active") => new()
    {
        ReplicaId = id,
        Epoch = 1,
        State = state,
        LeaseExpiresAt = DateTimeOffset.UnixEpoch,
        LeaseValid = true,
        AppliedSeq = 1,
        ServingSince = null,
        Version = "1.0.0",
        Protocol = 1,
        Sections = skipsValues is null
            ? []
            : [new ClusterStatusSection { Name = sectionName, Values = global::System.Text.Json.JsonElement.Parse(skipsValues), Age = TimeSpan.FromSeconds(ageSeconds) }],
        Fences = []
    };

    [Fact]
    public async Task List_prints_an_open_skip_with_its_id_type_seq_operator_and_reason()
    {
        var status = new FakeClusterStatus(Member("a", 1, $$"""{"open":[{{Skip(9)}}],"readAt":"2026-11-02T10:00:01+00:00"}"""));

        var (exitCode, output, error) = await ListAsync(status);

        exitCode.Should().Be(0);
        error.Should().BeEmpty();
        output.Should().Contain("9").And.Contain("device").And.Contain("42").And.Contain("ops").And.Contain("poisoned row");
    }

    [Fact]
    public async Task List_ignores_the_skips_read_of_a_draining_member()
    {
        var status = new FakeClusterStatus(
            Member("a", 5, $$"""{"open":[{{Skip(11, "live read")}}],"readAt":"2026-11-02T10:00:00+00:00"}"""),
            Member("b", 1, """{"open":[],"readAt":"2026-11-02T10:00:00+00:00"}""", state: "draining"));

        var (exitCode, output, _) = await ListAsync(status);

        exitCode.Should().Be(0);
        output.Should().Contain("live read");
    }

    [Fact]
    public async Task List_refuses_when_only_a_draining_member_reports_the_skips()
    {
        var status = new FakeClusterStatus(Member("a", 1, """{"open":[],"readAt":"2026-11-02T10:00:00+00:00"}""", state: "draining"));

        var (exitCode, _, error) = await ListAsync(status);

        exitCode.Should().Be(1);
        error.Should().Contain("No member reports a skips section");
    }

    [Fact]
    public async Task List_says_so_when_no_skip_is_open()
    {
        var status = new FakeClusterStatus(Member("a", 1, """{"open":[],"readAt":"2026-11-02T10:00:01+00:00"}"""));

        var (exitCode, output, _) = await ListAsync(status);

        exitCode.Should().Be(0);
        output.Should().Contain("No open skips");
    }

    [Fact]
    public async Task List_reads_the_freshest_report_so_a_stale_fenced_member_cannot_show_a_closed_skip()
    {
        var status = new FakeClusterStatus(
            Member("a", 20, $$"""{"open":[{{Skip(9, "stale")}}]}"""),
            Member("b", 2, $$"""{"open":[{{Skip(11, "fresh")}}]}"""));

        var (exitCode, output, _) = await ListAsync(status);

        exitCode.Should().Be(0);
        output.Should().Contain("fresh").And.NotContain("stale");
    }

    [Fact]
    public async Task List_skips_a_member_that_has_not_read_the_skips_yet()
    {
        var status = new FakeClusterStatus(
            Member("a", 1, """{"open":null,"readAt":null}"""),
            Member("b", 5, $$"""{"open":[{{Skip(11)}}]}"""));

        var (exitCode, output, _) = await ListAsync(status);

        exitCode.Should().Be(0);
        output.Should().Contain("11");
    }

    public static TheoryData<string?, string> NoUsableReport() => new()
    {
        { null, "skips" },
        { """{"open":[]}""", "reeve" },
        { """{"open":null,"readAt":null}""", "skips" },
    };

    [Theory]
    [MemberData(nameof(NoUsableReport))]
    public async Task List_fails_rather_than_print_an_empty_list_when_no_member_reports_skips(string? values, string section)
    {
        var (exitCode, output, error) = await ListAsync(new FakeClusterStatus(Member("a", 1, values, section)));

        exitCode.Should().Be(1);
        output.Should().BeEmpty();
        error.Should().Contain("skips");
    }

    [Fact]
    public async Task List_fails_when_the_cluster_has_no_members()
    {
        var (exitCode, output, error) = await ListAsync(new FakeClusterStatus());

        exitCode.Should().Be(1);
        output.Should().BeEmpty();
        error.Should().Contain("skips");
    }

    public static TheoryData<string, string> ChangedShapes() => new()
    {
        { """{"pending":[]}""", "open" },
        { """{"open":"none"}""", "open" },
        { """{"open":[{"id":9,"aggregateType":"device","fromSeq":42,"reason":"r","openedBy":"ops"}]}""", "openedAt" },
        { """{"open":[{"id":9,"type":"device","fromSeq":42,"reason":"r","openedBy":"ops","openedAt":"t"}]}""", "aggregateType" },
        { """{"open":[{"id":"nine","aggregateType":"device","fromSeq":42,"reason":"r","openedBy":"ops","openedAt":"t"}]}""", "id" },
    };

    [Theory]
    [MemberData(nameof(ChangedShapes))]
    public async Task List_fails_and_names_the_key_when_the_library_changed_the_skips_section(string values, string key)
    {
        var (exitCode, output, error) = await ListAsync(new FakeClusterStatus(Member("a", 1, values)));

        exitCode.Should().Be(1);
        output.Should().BeEmpty();
        error.Should().Contain(key);
    }

    [Fact]
    public async Task List_names_the_open_key_when_a_member_report_lacks_it()
    {
        var (exitCode, output, error) = await ListAsync(new FakeClusterStatus(Member("a", 1, """{"pending":[]}""")));

        exitCode.Should().Be(1);
        output.Should().BeEmpty();
        error.Should().Contain("expected shape").And.Contain("'open'");
    }

    [Fact]
    public async Task List_reads_the_report_with_the_newest_read_not_the_newest_write()
    {
        var status = new FakeClusterStatus(
            Member("a", 1, $$"""{"open":[{{Skip(9, "old read")}}],"readAt":"2026-11-02T10:00:00+00:00"}"""),
            Member("b", 9, $$"""{"open":[{{Skip(11, "new read")}}],"readAt":"2026-11-02T10:00:30+00:00"}"""));

        var (exitCode, output, _) = await ListAsync(status);

        exitCode.Should().Be(0);
        output.Should().Contain("new read").And.NotContain("old read");
    }

    [Fact]
    public async Task List_says_when_the_skips_were_read_so_a_just_opened_skip_is_not_mistaken_for_absent()
    {
        var status = new FakeClusterStatus(Member("a", 1, """{"open":[],"readAt":"2026-11-02T10:00:01+00:00"}"""));

        var (_, output, _) = await ListAsync(status);

        output.Should().Contain("2026-11-02 10:00:01");
    }

    [Fact]
    public async Task List_keeps_control_characters_in_any_field_off_the_terminal()
    {
        var hostile = """{"open":[{"id":9,"aggregateType":"dev\u001b[2Jice","fromSeq":42,"reason":"a\nSkip 99: forged","openedBy":"o\rps","openedAt":"t"}]}""";

        var (exitCode, output, _) = await ListAsync(new FakeClusterStatus(Member("a", 1, hostile)));

        exitCode.Should().Be(0);
        output.Should().NotContainAny("\u001b", "\r");
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(2, "a header and one skip line");
    }

    [Fact]
    public async Task List_exits_1_when_the_status_cannot_be_read()
    {
        var (exitCode, output, error) = await ListAsync(new FakeClusterStatus { Failure = new TimeoutException("budget") });

        exitCode.Should().Be(1);
        output.Should().BeEmpty();
        error.Should().Contain("budget");
    }

    [Fact]
    public async Task List_exits_1_with_a_timeout_message_when_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var (exitCode, _, error) = await ListAsync(new FakeClusterStatus(), cancellation.Token);

        exitCode.Should().Be(1);
        error.Should().Contain("timed out").And.NotContain("standby");
    }

    private sealed class FakeClusterStatus(params ClusterMemberStatus[] members) : IClusterStatus
    {
        public Exception? Failure { get; init; }

        public Task<ClusterStatusRead> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure is null
                ? Task.FromResult(new ClusterStatusRead { ReadAt = DateTimeOffset.UnixEpoch, Members = members })
                : Task.FromException<ClusterStatusRead>(Failure);
        }
    }

    private sealed class FakeChangeSkip : IChangeSkip
    {
        public SkipOpenResult OpenResult { get; init; } = new SkipOpenResult.Opened(1);

        public long CloseResult { get; init; } = 1;

        public Exception? Failure { get; init; }

        public bool WaitForOpenCancellation { get; init; }

        public TaskCompletionSource OpenStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<SkipRequest> OpenRequests { get; } = [];

        public List<(long Id, string By)> CloseCalls { get; } = [];

        public int Calls => OpenRequests.Count + CloseCalls.Count;

        public async Task<SkipOpenResult> OpenAsync(SkipRequest request, CancellationToken cancellationToken = default)
        {
            OpenRequests.Add(request);
            if (WaitForOpenCancellation)
            {
                OpenStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Failure is null ? OpenResult : throw Failure;
        }

        public Task<long> CloseAsync(long skipId, string closedBy, CancellationToken cancellationToken = default)
        {
            CloseCalls.Add((skipId, closedBy));
            return Failure is null ? Task.FromResult(CloseResult) : Task.FromException<long>(Failure);
        }
    }
}
