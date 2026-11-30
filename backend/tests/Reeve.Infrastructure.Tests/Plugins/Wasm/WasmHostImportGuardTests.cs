using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmHostImportGuardTests
{
    private static WasmCapabilityHostFunctions Sut(ILogger logger)
        => new(Substitute.For<IPluginHostServices>(), logger, config: null, Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

    private static (bool Ok, string? Error, string? Message) ParseEnvelope(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var ok = root.GetProperty("ok").GetBoolean();
        var error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        return (ok, error, message);
    }

    [Fact]
    public void A_reply_that_fits_is_written_whole_and_its_offset_returned()
    {
        var memory = new FakeGuestMemory();
        var sut = Sut(NullLogger.Instance);

        var offset = sut.Dispatch(memory, "cache_get", 8, _ => WasmAbi.Ok(new { v = 1 }));

        offset.Should().Be(64);
        memory.Writes.Should().ContainSingle();
        memory.Writes[0].Offset.Should().Be(64);
        memory.Writes[0].Bytes.Should().Equal(Encoding.UTF8.GetBytes(WasmAbi.Ok(new { v = 1 })));
    }

    [Fact]
    public void A_reply_that_does_not_fit_is_replaced_by_a_short_host_error()
    {
        var memory = new FakeGuestMemory { Allocate = n => n > 200 ? 0 : 64 };
        var sut = Sut(NullLogger.Instance);

        var offset = sut.Dispatch(memory, "cache_get", 8, _ => WasmAbi.Ok(new { big = new string('x', 1000) }));

        offset.Should().Be(64);
        memory.Writes.Should().ContainSingle();
        var envelope = ParseEnvelope(Encoding.UTF8.GetString(memory.Writes[0].Bytes));
        envelope.Ok.Should().BeFalse();
        envelope.Error.Should().Be("host_error");
    }

    [Fact]
    public void A_reply_that_does_not_fit_under_a_throwing_logger_still_gets_a_host_error()
    {
        var memory = new FakeGuestMemory { Allocate = n => n > 200 ? 0 : 64 };
        var sut = Sut(new ThrowingLogger());

        var offset = sut.Dispatch(memory, "cache_get", 8, _ => WasmAbi.Ok(new { big = new string('x', 1000) }));

        offset.Should().Be(64);
        memory.Writes.Should().ContainSingle();
        ParseEnvelope(Encoding.UTF8.GetString(memory.Writes[0].Bytes)).Error.Should().Be("host_error");
    }

    [Fact]
    public void A_reply_is_never_written_into_a_block_shorter_than_it()
    {
        var memory = new FakeGuestMemory { Allocate = _ => 64, Length = _ => 1 };
        var sut = Sut(NullLogger.Instance);

        var offset = sut.Dispatch(memory, "cache_get", 8, _ => WasmAbi.Ok(new { v = 1 }));

        offset.Should().Be(0);
        memory.Writes.Should().BeEmpty();
    }

    [Fact]
    public void When_nothing_fits_the_import_returns_zero_and_writes_nothing()
    {
        var memory = new FakeGuestMemory { Allocate = _ => 0 };
        var sut = Sut(NullLogger.Instance);

        var offset = sut.Dispatch(memory, "cache_get", 8, _ => WasmAbi.Ok(new { v = 1 }));

        offset.Should().Be(0);
        memory.Writes.Should().BeEmpty();
    }

    [Fact]
    public void A_write_that_throws_returns_zero_instead_of_throwing()
    {
        var memory = new FakeGuestMemory
        {
            OnWrite = (_, _) => throw new InvalidOperationException("Destination block length is less than source block length."),
        };
        var sut = Sut(NullLogger.Instance);

        var act = () => sut.Dispatch(memory, "cache_get", 8, _ => WasmAbi.Ok());

        act.Should().NotThrow().Which.Should().Be(0);
    }

    [Fact]
    public void A_write_that_throws_under_a_throwing_logger_returns_zero()
    {
        var memory = new FakeGuestMemory
        {
            OnWrite = (_, _) => throw new InvalidOperationException("Destination block length is less than source block length."),
        };
        var sut = Sut(new ThrowingLogger());

        var act = () => sut.Dispatch(memory, "cache_get", 8, _ => WasmAbi.Ok());

        act.Should().NotThrow().Which.Should().Be(0);
    }

    [Fact]
    public void An_unreadable_request_is_answered_with_invalid_request_and_the_handler_is_not_called()
    {
        var memory = new FakeGuestMemory { Read = _ => throw new InvalidOperationException("gone") };
        var sut = Sut(NullLogger.Instance);
        var called = false;

        var offset = sut.Dispatch(memory, "cache_get", 8, _ => { called = true; return WasmAbi.Ok(); });

        offset.Should().Be(64);
        memory.Writes.Should().ContainSingle();
        ParseEnvelope(Encoding.UTF8.GetString(memory.Writes[0].Bytes)).Error.Should().Be("invalid_request");
        called.Should().BeFalse();
    }

    [Fact]
    public void A_handler_that_throws_under_a_throwing_logger_still_gets_a_host_error()
    {
        var memory = new FakeGuestMemory();
        var sut = Sut(new ThrowingLogger());

        var offset = sut.Dispatch(memory, "cache_get", 8, _ => throw new InvalidOperationException("boom"));

        offset.Should().Be(64);
        memory.Writes.Should().ContainSingle();
        var envelope = ParseEnvelope(Encoding.UTF8.GetString(memory.Writes[0].Bytes));
        envelope.Error.Should().Be("host_error");
        envelope.Message.Should().Contain("boom");
    }

    [Fact]
    public void The_log_import_drops_a_logger_that_throws()
    {
        var sut = Sut(new ThrowingLogger());

        var act = () => sut.Log(new FakeGuestMemory(), 2, 8);

        act.Should().NotThrow();
    }

    [Fact]
    public void The_log_import_logs_an_unreadable_message_as_unreadable()
    {
        var logger = new RecordingLogger();
        var sut = Sut(logger);
        var memory = new FakeGuestMemory { Read = _ => throw new InvalidOperationException("gone") };

        sut.Log(memory, 2, 8);

        logger.Messages.Should().ContainSingle().Which.Should().Be("<unreadable>");
    }

    private static readonly WasmBaselineImportLimits TwoPerMinute = new()
    {
        Window = TimeSpan.FromMinutes(1),
        AuditWritesPerWindow = 2,
        IssueRaisesPerWindow = 2,
        IssueClearsPerWindow = 2,
        LogLinesPerWindow = 2,
    };

    private static WasmCapabilityHostFunctions BudgetedSut(IPluginHostServices host, ILogger logger, TimeProvider time)
        => new(host, logger, config: null, Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry(),
            baselineBudget: new WasmBaselineImportBudget(TwoPerMinute, time));

    [Theory]
    [InlineData("audit_write", """{"action":"sent","entityType":"notification"}""")]
    [InlineData("issue_raise", """{"code":"offline","severity":"Warning","message":"gone #"}""")]
    [InlineData("issue_clear", """{"code":"offline"}""")]
    public void A_baseline_writer_past_its_budget_is_dropped_with_one_warning_until_the_window_ends(string import, string request)
    {
        var host = Substitute.For<IPluginHostServices>();
        var audit = Substitute.For<IPluginAuditSink>();
        var issues = Substitute.For<Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry>();
        host.AuditSink.Returns(audit);
        host.IssueRegistry.Returns(issues);
        var logger = new RecordingLogger();
        var time = new FakeTimeProvider();
        var sut = BudgetedSut(host, logger, time);

        var replies = Enumerable.Range(0, 4)
            .Select(i => ParseEnvelope(sut.InvokeCapability(import, request.Replace("#", i.ToString())))).ToList();

        replies.Select(r => r.Ok).Should().Equal(true, true, false, false);
        replies[2].Error.Should().Be("host_error");
        logger.Messages.Should().ContainSingle(m => m.Contains(import));
        audit.ReceivedCalls().Count().Should().Be(import == "audit_write" ? 2 : 0);
        issues.ReceivedCalls().Count().Should().Be(import is "issue_raise" or "issue_clear" ? 2 : 0);

        time.Advance(TwoPerMinute.Window);

        ParseEnvelope(sut.InvokeCapability(import, request.Replace("#", "4"))).Ok.Should().BeTrue();
    }

    [Fact]
    public void An_instance_can_raise_only_a_bounded_set_of_distinct_issue_codes()
    {
        var host = Substitute.For<IPluginHostServices>();
        var issues = Substitute.For<Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry>();
        host.IssueRegistry.Returns(issues);
        var roomy = new WasmBaselineImportLimits { IssueRaisesPerWindow = 1000 };
        var sut = new WasmCapabilityHostFunctions(host, NullLogger.Instance, config: null, Guid.NewGuid(),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry(),
            baselineBudget: new WasmBaselineImportBudget(roomy, new FakeTimeProvider()));
        static string Raise(int i) => $$"""{"code":"code-{{i}}","severity":"Warning","message":"gone"}""";

        var replies = Enumerable.Range(0, WasmCapabilityHostFunctions.MaxDistinctIssueCodes + 1)
            .Select(i => ParseEnvelope(sut.InvokeCapability("issue_raise", Raise(i)))).ToList();

        replies.Take(WasmCapabilityHostFunctions.MaxDistinctIssueCodes).Should().NotBeEmpty().And.OnlyContain(r => r.Ok);
        replies[^1].Ok.Should().BeFalse();
        replies[^1].Error.Should().Be("host_error");
        ParseEnvelope(sut.InvokeCapability("issue_raise", Raise(0))).Ok.Should().BeTrue("a code already raised is not a new one");
        issues.ReceivedCalls().Count().Should().Be(WasmCapabilityHostFunctions.MaxDistinctIssueCodes + 1);
    }

    [Fact]
    public void A_case_variant_of_a_raised_issue_code_counts_as_a_new_code_and_the_first_drop_is_logged_once()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.IssueRegistry.Returns(Substitute.For<Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry>());
        var logger = new RecordingLogger();
        var roomy = new WasmBaselineImportLimits { IssueRaisesPerWindow = 1000 };
        var sut = new WasmCapabilityHostFunctions(host, logger, config: null, Guid.NewGuid(),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry(),
            baselineBudget: new WasmBaselineImportBudget(roomy, new FakeTimeProvider()));
        static string Raise(string code) => $$"""{"code":"{{code}}","severity":"Warning","message":"gone"}""";
        for (var i = 0; i < WasmCapabilityHostFunctions.MaxDistinctIssueCodes; i++)
        {
            sut.InvokeCapability("issue_raise", Raise($"x{i}"));
        }

        var variants = Enumerable.Range(0, 3).Select(i => ParseEnvelope(sut.InvokeCapability("issue_raise", Raise($"X{i}"))).Ok).ToList();

        variants.Should().NotBeEmpty().And.OnlyContain(ok => !ok);
        logger.Messages.Count(m => m.Contains("distinct issue codes")).Should().Be(1);
    }

    [Fact]
    public void Re_raising_an_unchanged_issue_is_charged_like_any_other_raise()
    {
        var host = Substitute.For<IPluginHostServices>();
        var issues = Substitute.For<Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry>();
        host.IssueRegistry.Returns(issues);
        var sut = BudgetedSut(host, new RecordingLogger(), new FakeTimeProvider());
        const string same = """{"code":"offline","severity":"Warning","message":"gone"}""";

        var replies = Enumerable.Range(0, 3).Select(_ => ParseEnvelope(sut.InvokeCapability("issue_raise", same)).Ok).ToList();

        replies.Should().Equal(true, true, false);
        issues.ReceivedCalls().Count().Should().Be(2);
    }

    [Fact]
    public void A_log_line_below_the_enabled_level_does_not_use_the_budget()
    {
        var logger = new RecordingLogger { MinLevel = LogLevel.Information };
        var sut = BudgetedSut(Substitute.For<IPluginHostServices>(), logger, new FakeTimeProvider());
        var memory = new FakeGuestMemory { Read = _ => "guest line" };

        for (var i = 0; i < 5; i++)
        {
            sut.Log(memory, 1, 8);
        }

        sut.Log(memory, 3, 8);
        sut.Log(memory, 3, 8);

        logger.Messages.Should().Equal("guest line", "guest line");
    }

    [Fact]
    public void The_log_import_drops_lines_past_its_budget_with_one_warning_until_the_window_ends()
    {
        var logger = new RecordingLogger();
        var time = new FakeTimeProvider();
        var sut = BudgetedSut(Substitute.For<IPluginHostServices>(), logger, time);
        var memory = new FakeGuestMemory { Read = _ => "guest line" };

        for (var i = 0; i < 5; i++)
        {
            sut.Log(memory, 2, 8);
        }

        logger.Messages.Count(m => m == "guest line").Should().Be(2);
        logger.Messages.Should().ContainSingle(m => m.Contains("'log'"));

        time.Advance(TwoPerMinute.Window);
        sut.Log(memory, 2, 8);

        logger.Messages.Count(m => m == "guest line").Should().Be(3);
    }

    private sealed class FakeGuestMemory : IGuestMemory
    {
        public Func<long, string> Read { get; init; } = _ => "{}";

        public Func<long, long> Allocate { get; init; } = _ => 64;

        public Func<long, long> Length { get; init; } = _ => long.MaxValue;

        public Action<long, byte[]>? OnWrite { get; init; }

        public List<(long Offset, byte[] Bytes)> Writes { get; } = [];

        public string ReadString(long offset) => Read(offset);

        public long AllocateBlock(long length) => Allocate(length);

        public long BlockLength(long offset) => Length(offset);

        public void WriteBytes(long offset, byte[] bytes)
        {
            OnWrite?.Invoke(offset, bytes);
            Writes.Add((offset, bytes));
        }
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => throw new InvalidOperationException("logger down");
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public LogLevel MinLevel { get; init; } = LogLevel.Trace;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= MinLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
