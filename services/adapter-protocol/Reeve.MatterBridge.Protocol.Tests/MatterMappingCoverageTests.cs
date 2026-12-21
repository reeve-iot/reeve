using System.Reflection;
using System.Text.Json.Nodes;

using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;

namespace Reeve.MatterBridge.Protocol.Tests;

public sealed class MatterMappingCoverageTests
{
    private const string FixtureRelativePath = "fixtures/canonical-catalog.conformance.json";

    private static JsonObject LoadFixture()
    {
        var assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        var path = Path.Combine(assemblyDir, FixtureRelativePath);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"Conformance fixture not found at '{path}'. It must be copied next to the test assembly " +
                "(CopyToOutputDirectory) from Reeve.MatterBridge.Protocol/fixtures/. Regenerate it with " +
                "`dotnet run --project tools/gen-matter-conformance`.", path);
        }

        return (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
    }

    private static JsonObject BuildLiveProjection()
    {
        var root = new JsonObject();

        var deviceTypes = new JsonArray();
        foreach (DeviceType dt in Enum.GetValues<DeviceType>())
        {
            deviceTypes.Add(dt.ToString());
        }

        root["deviceTypes"] = deviceTypes;

        var capabilityKinds = new JsonArray();
        foreach (CapabilityKind kind in Enum.GetValues<CapabilityKind>())
        {
            capabilityKinds.Add(kind.ToString());
        }

        root["capabilityKinds"] = capabilityKinds;

        var catalog = new JsonObject();
        var distinctKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (DeviceType dt in Enum.GetValues<DeviceType>())
        {
            if (!CanonicalCapabilityCatalog.All.TryGetValue(dt, out var caps))
            {
                continue;
            }

            var list = new JsonArray();
            foreach (var cap in caps)
            {
                var entry = new JsonObject { ["key"] = cap.Key, ["kind"] = cap.Kind.ToString() };
                if (cap.AllowedTokens is { Count: > 0 })
                {
                    var tokens = new JsonArray();
                    foreach (var t in cap.AllowedTokens)
                    {
                        tokens.Add(t);
                    }

                    entry["allowedTokens"] = tokens;
                }

                list.Add(entry);
                distinctKeys.Add(cap.Key);
            }

            catalog[dt.ToString()] = list;
        }

        root["catalog"] = catalog;
        root["distinctKeyCount"] = distinctKeys.Count;

        var channelMembers = new JsonObject();
        foreach (var (deviceType, entries) in CanonicalCapabilityCatalog.ChannelMembers.OrderBy(entry => entry.Key))
        {
            var list = new JsonArray();
            foreach (var member in entries)
            {
                var entry = new JsonObject { ["key"] = member.Key, ["kind"] = member.Kind.ToString() };
                if (member.AllowedTokens is { Count: > 0 })
                {
                    var tokens = new JsonArray();
                    foreach (var t in member.AllowedTokens)
                    {
                        tokens.Add(t);
                    }

                    entry["allowedTokens"] = tokens;
                }

                list.Add(entry);
            }

            channelMembers[deviceType.ToString()] = list;
        }

        root["channelMembers"] = channelMembers;

        var optionSemantics = new JsonObject();
        foreach (var (key, tokens) in CanonicalOptionSemantics.All.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
        {
            var list = new JsonArray();
            foreach (var token in tokens)
            {
                list.Add(token);
            }

            optionSemantics[key] = list;
        }

        root["optionSemantics"] = optionSemantics;

        return (JsonObject)JsonNode.Parse(root.ToJsonString())!;
    }

    [Fact]
    public void Committed_fixture_exactly_equals_the_live_catalog_projection()
    {
        var fixture = LoadFixture();
        var live = BuildLiveProjection();

        foreach (var section in new[] { "deviceTypes", "capabilityKinds", "catalog", "distinctKeyCount", "channelMembers", "optionSemantics" })
        {
            Assert.True(
                GoldenFixture.DeepEquals(fixture[section], live[section]),
                $"Conformance fixture section '{section}' has DRIFTED from the live " +
                "CanonicalCapabilityCatalog.All. Regenerate it: " +
                "`dotnet run --project tools/gen-matter-conformance`.\n" +
                $"  committed: {fixture[section]?.ToJsonString()}\n" +
                $"  live:      {live[section]?.ToJsonString()}");
        }

        var fixtureSections = fixture.Select(kvp => kvp.Key).Where(k => !k.StartsWith('_')).OrderBy(k => k);
        var liveSections = live.Select(kvp => kvp.Key).Where(k => !k.StartsWith('_')).OrderBy(k => k);
        Assert.Equal(liveSections, fixtureSections);
    }

    [Fact]
    public void Distinct_key_count_is_computed_from_the_catalog_not_hard_coded()
    {
        var derivedCount = CanonicalCapabilityCatalog.All
            .SelectMany(kvp => kvp.Value)
            .Select(c => c.Key)
            .Distinct(StringComparer.Ordinal)
            .Count();

        var fixture = LoadFixture();
        var committed = fixture["distinctKeyCount"]!.GetValue<int>();

        Assert.Equal(derivedCount, committed);

        Assert.True(derivedCount > 100, $"expected a substantial catalog, got {derivedCount} keys");
    }

    [Fact]
    public void Every_capability_kind_appears_in_the_catalog_surface()
    {
        var usedKinds = CanonicalCapabilityCatalog.All
            .SelectMany(kvp => kvp.Value)
            .Select(c => c.Kind)
            .ToHashSet();

        foreach (CapabilityKind kind in Enum.GetValues<CapabilityKind>())
        {
            Assert.True(usedKinds.Contains(kind), $"CapabilityKind.{kind} is declared but used by no catalog key.");
        }
    }
}
