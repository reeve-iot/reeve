using System.Reflection;
using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Tests;

public sealed class DefaultInterfaceBodyGuardTests
{
    private static readonly IReadOnlyDictionary<string, string> Allowlist = new Dictionary<string, string>
    {
        ["IOnboardingHandler.ResumePendingAsync"] =
            "Deliberate. Resume-on-launch is Matter-specific: it retries the un-acked `complete` that "
            + "MatterOnboardingHandler's durable hold recorded. A handler for an ecosystem with no "
            + "durable hold has genuinely nothing to resume, so 'do nothing' is the correct behaviour rather than a "
            + "forgotten one — which is the ONE condition that distinguishes a legitimate default from the bug "
            + "class. Contained by OnboardingHandlerSeamGuardTests."
            + "The_set_of_production_onboarding_handlers_is_exactly_the_allowlist, so a new handler reddens a guard "
            + "rather than silently never resuming.",
    };

    private static IReadOnlyList<string> DefaultBodies(IEnumerable<Type> types)
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        var found = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var type in types.Where(t => t.IsInterface))
        {
            foreach (var method in type.GetMethods(All).Where(m => !m.IsAbstract && !m.IsStatic))
            {
                var name = method.IsSpecialName && method.Name.Contains('_')
                    ? method.Name[(method.Name.IndexOf('_') + 1)..]
                    : method.Name;

                found.Add($"{type.Name}.{name}");
            }
        }

        return [.. found];
    }

    private static Type[] CoreTypes() => typeof(IAppNavigator).Assembly.GetTypes();

    private static IReadOnlyList<string> StaleAllowlistEntries(IReadOnlyList<string> actual) =>
        [.. Allowlist.Keys.Where(member => !actual.Contains(member))];

    [Fact]
    public void The_scan_sees_the_whole_Core_interface_surface()
    {
        var interfaces = CoreTypes().Where(t => t.IsInterface).ToList();

        interfaces.Should().HaveCountGreaterThan(
            30, "Reeve.Mobile.Core declares dozens of interfaces; a scan finding a handful is not scanning the tree");

        foreach (var expected in new[] { "IAppNavigator", "IOnboardingHandler", "IDialogService" })
        {
            interfaces.Select(t => t.Name).Should().Contain(expected,
                "{0} is a seam this guard exists to cover; if the scan cannot see it, the scan is wrong", expected);
        }
    }

    [Fact]
    public void No_interface_in_Core_carries_a_default_member_body_outside_the_allowlist()
    {
        var offenders = DefaultBodies(CoreTypes()).Where(m => !Allowlist.ContainsKey(m)).ToList();

        offenders.Should().BeEmpty(
            "a default interface body is a member that silently does nothing when an implementer forgets it — no "
            + "CS0535, no warning, no exception, just a call that returns having done nothing while the caller "
            + "reports success (IOnboardingSessionStore.CancelAsync shipped as `=> Task.CompletedTask;`, so the "
            + "service answered 200 OK / Cancelled over a row still Pending). Make the member abstract. If an "
            + "implementer is out of scope for the batch, that is a batching problem to raise, not a default to "
            + "write. If the default is genuinely correct behaviour rather than forgotten behaviour, add it to this "
            + "file's Allowlist WITH its reason and the guard that contains it. Offenders: "
            + string.Join(", ", offenders));
    }

    [Fact]
    public void Every_allowlist_entry_still_matches_a_real_default_body()
    {
        var stale = StaleAllowlistEntries(DefaultBodies(CoreTypes()));

        stale.Should().BeEmpty(
            "these allowlist entries no longer match any default body in Core. If the default was retired — good — "
            + "DELETE the entry; leaving it makes the allowlist a licence with no subject, so the next member to be "
            + "named the same way inherits an exemption nobody granted it, while the entry reads as evidence that a "
            + "decision was made and still applies. Stale: " + string.Join(", ", stale));

        Allowlist.Should().HaveCount(1,
            "exactly one default body is sanctioned in mobile production. Growing this set is the thing the guard "
            + "exists to make visible, so the count is asserted rather than left implicit");
        Allowlist.Values.Should().NotBeEmpty().And.OnlyContain(r => r.Length > 80,
            "an allowlist entry must carry a real reason and name what contains it — a bare member name is an "
            + "exemption with no argument behind it");
    }

    [Fact]
    public void The_detector_flags_the_default_bodies_it_exists_to_catch()
    {
        var detected = DefaultBodies([
            typeof(ISyntheticCleanSeam),
            typeof(ISyntheticExpressionBodiedDefault),
            typeof(ISyntheticBlockBodiedDefault),
            typeof(ISyntheticDefaultProperty),
            typeof(ISyntheticStaticHelperOnly),
        ]);

        detected.Should().BeEquivalentTo([
            "ISyntheticExpressionBodiedDefault.CancelAsync",
            "ISyntheticBlockBodiedDefault.SweepAsync",
            "ISyntheticDefaultProperty.IsReady",
        ]);

        detected.Should().NotContain("ISyntheticCleanSeam.DoAsync",
            "an abstract member is the compliant form; flagging it would make the guard unsatisfiable");
        detected.Should().NotContain("ISyntheticStaticHelperOnly.Parse",
            "a static member on an interface has a body by definition and cannot be forgotten by an implementer, "
            + "so it is not this failure class — excluding it is a decision, and this pins it");

        StaleAllowlistEntries(["ISomethingElse.Whatever"]).Should().Equal([.. Allowlist.Keys],
            "an allowlist entry matching nothing must be REPORTED, not silently tolerated; a guard whose exemption "
            + "list has drifted off its subject is the same 'green read as coverage' failure one level up");
        StaleAllowlistEntries(DefaultBodies(CoreTypes())).Should().BeEmpty(
            "and the real tree must not be reported stale, or the detector would be unsatisfiable");
    }

    private interface ISyntheticCleanSeam
    {
        Task DoAsync(CancellationToken ct);
    }

    private interface ISyntheticExpressionBodiedDefault
    {
        Task CancelAsync(Guid sessionId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private interface ISyntheticBlockBodiedDefault
    {
        Task SweepAsync(CancellationToken ct = default)
        {
            return Task.CompletedTask;
        }
    }

    private interface ISyntheticDefaultProperty
    {
        bool IsReady => false;
    }

    private interface ISyntheticStaticHelperOnly
    {
        static int Parse(string raw) => int.Parse(raw);

        Task DoAsync(CancellationToken ct);
    }
}
