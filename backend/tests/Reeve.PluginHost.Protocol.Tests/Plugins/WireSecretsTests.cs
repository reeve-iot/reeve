using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class WireSecretsTests
{
    private const string Secret = "hunter2-recognisable-secret-value";

    private static readonly Regex SecretLikeName = new("secret|password|token|credential|passcode|networkkey|privatekey", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Dictionary<Type, Func<object>> Holders = new()
    {
        [typeof(PoolEgressSettings)] = () => new PoolEgressSettings("127.0.0.1", 1080, "instance", Secret, 5000, 1048576),
        [typeof(ScopeGrant)] = () => new ScopeGrant(
            "reeve.demo", "/plugins/demo.dll", "ab12", "replica", [], true, [], 2, [],
            new PoolEgressSettings("127.0.0.1", 1080, "instance", Secret, 5000, 1048576)),
        [typeof(CreateInstanceRequest)] = () => new CreateInstanceRequest(
            Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(),
            new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", [], true, [], 2, [], new PoolEgressSettings("127.0.0.1", 1080, "instance", Secret, 5000, 1048576))),
        [typeof(OpenScopeRequest)] = () => new OpenScopeRequest(
            Guid.NewGuid(), Guid.NewGuid(),
            new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", [], true, [], 2, [], new PoolEgressSettings("127.0.0.1", 1080, "instance", Secret, 5000, 1048576))),
        [typeof(OAuthRefreshContext)] = () => new OAuthRefreshContext("https://t.example/token", "client", Secret),
        [typeof(OAuthRefreshContextSetRequest)] = () => new OAuthRefreshContextSetRequest(Guid.NewGuid(), new OAuthRefreshContext("https://t.example/token", "client", Secret)),
        [typeof(OAuthClientTokenSet)] = () => new OAuthClientTokenSet(Secret, Secret + "-refresh", DateTimeOffset.UnixEpoch, "read"),
        [typeof(PushDeviceListResponse)] = () => new PushDeviceListResponse([new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "android", Token = Secret }]),
        [typeof(BlockExecuteRequest)] = () => new BlockExecuteRequest(
            "reeve.demo.block", new Dictionary<string, JsonElement> { ["Headers"] = JsonDocument.Parse($"{{\"k\":\"{Secret}\"}}").RootElement.Clone() }, "node", Guid.NewGuid(), Guid.NewGuid(), ["Out"], Guid.NewGuid()),
        [typeof(BlockExecuteResponse)] = () => new BlockExecuteResponse(new Dictionary<string, JsonElement> { ["Out"] = JsonDocument.Parse($"\"{Secret}\"").RootElement.Clone() }),
        [typeof(BlockSecretRevealResponse)] = () => new BlockSecretRevealResponse(new Dictionary<string, string> { ["Authorization"] = Secret }),
        [typeof(OAuthTokensResponse)] = () => new OAuthTokensResponse(new OAuthClientTokenSet(Secret, Secret + "-refresh", DateTimeOffset.UnixEpoch, "read")),
    };

    public static TheoryData<string> Names => new(Holders.Keys.Select(type => type.Name).OrderBy(name => name));

    [Theory]
    [MemberData(nameof(Names))]
    public void No_record_prints_its_secret(string name)
    {
        var record = Holders.Single(holder => holder.Key.Name == name).Value();

        var text = record.ToString()!;

        text.Should().NotBeNullOrEmpty();
        text.Should().NotContain(Secret);
    }

    [Fact]
    public void Every_wire_record_with_a_secret_looking_member_is_in_the_list()
    {
        var wire = typeof(PoolPluginJson).Assembly.GetTypes()
            .Where(type => type.Namespace == typeof(PoolPluginJson).Namespace && type.IsSealed && !type.IsAbstract && type.GetMethod("<Clone>$") is not null)
            .ToList();

        var unlisted = wire
            .Where(type => !Holders.ContainsKey(type) && MemberNamesReachedFrom(type).Any(member => SecretLikeName.IsMatch(member)))
            .Select(type => type.Name)
            .ToList();

        wire.Should().HaveCountGreaterThan(50);
        unlisted.Should().BeEmpty("a record whose member holds a secret must override PrintMembers and be listed with its secret above");
    }

    private static IEnumerable<string> MemberNamesReachedFrom(Type type)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            yield return property.Name;
            foreach (var inner in Unwrap(property.PropertyType).Where(candidate => candidate.Namespace?.StartsWith("Reeve.", StringComparison.Ordinal) == true))
            {
                foreach (var member in inner.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    yield return member.Name;
                }
            }
        }
    }

    private static IEnumerable<Type> Unwrap(Type type) =>
        type.IsGenericType ? type.GetGenericArguments().SelectMany(Unwrap) : [Nullable.GetUnderlyingType(type) ?? type];
}
