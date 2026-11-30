using System.Diagnostics;
using AwesomeAssertions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public sealed class TestTempRootSweepTests : IDisposable
{
    private readonly string _runs = Path.Combine(Path.GetTempPath(), "sweep-" + Guid.NewGuid().ToString("N"));

    public TestTempRootSweepTests() => Directory.CreateDirectory(_runs);

    public void Dispose() => Directory.Delete(_runs, recursive: true);

    private string MakeRun(int ownerPid)
    {
        var name = $"{ownerPid}-{Guid.NewGuid():N}"[..24];
        File.WriteAllText(Path.Combine(_runs, name + ".lock"), "");
        Directory.CreateDirectory(Path.Combine(_runs, name, "nested"));
        File.WriteAllText(Path.Combine(_runs, name, "nested", "leftover.txt"), "x");
        return name;
    }

    private bool Exists(string name) => Directory.Exists(Path.Combine(_runs, name));

    private bool LockExists(string name) => File.Exists(Path.Combine(_runs, name + ".lock"));

    private static int DeadPid()
    {
        using var process = Process.Start(new ProcessStartInfo("true") { UseShellExecute = false })!;
        process.WaitForExit();
        return process.Id;
    }

    [Fact]
    public void A_run_whose_owner_is_gone_and_whose_lock_is_free_is_removed_with_its_lock()
    {
        var dead = MakeRun(DeadPid());

        TestTempRoot.SweepDeadRuns(_runs, TimeSpan.Zero);

        Exists(dead).Should().BeFalse();
        LockExists(dead).Should().BeFalse();
    }

    [Fact]
    public void A_run_whose_lock_is_held_is_kept_even_when_its_pid_looks_dead()
    {
        var live = MakeRun(DeadPid());
        using var held = new FileStream(Path.Combine(_runs, live + ".lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        TestTempRoot.SweepDeadRuns(_runs, TimeSpan.Zero);

        Exists(live).Should().BeTrue();
        LockExists(live).Should().BeTrue();
    }

    [Fact]
    public void A_run_whose_owner_process_is_alive_is_kept_even_when_its_lock_is_free()
    {
        var live = MakeRun(Environment.ProcessId);

        TestTempRoot.SweepDeadRuns(_runs, TimeSpan.Zero);

        Exists(live).Should().BeTrue();
        LockExists(live).Should().BeTrue();
    }

    [Fact]
    public void A_run_younger_than_the_grace_is_kept()
    {
        var fresh = MakeRun(DeadPid());

        TestTempRoot.SweepDeadRuns(_runs, TimeSpan.FromHours(1));

        Exists(fresh).Should().BeTrue();
    }

    [Fact]
    public void A_directory_with_no_lock_is_removed_once_past_the_grace_and_kept_before()
    {
        var orphan = Path.Combine(_runs, "orphan");
        Directory.CreateDirectory(Path.Combine(orphan, "nested"));

        TestTempRoot.SweepDeadRuns(_runs, TimeSpan.FromHours(1));
        Directory.Exists(orphan).Should().BeTrue();

        Directory.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddHours(-2));
        TestTempRoot.SweepDeadRuns(_runs, TimeSpan.FromHours(1));
        Directory.Exists(orphan).Should().BeFalse();
    }
}
