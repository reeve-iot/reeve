# Plugin Authoring TestKit reference

`Reeve.PluginAuthoring.TestKit` is the NuGet package that plugin authors reference from their test project. Its source
is in [github.com/reeve-iot/reeve-testkit](https://github.com/reeve-iot/reeve-testkit), and the package is published
to nuget.org beside the SDK packages. The scaffolded `tests/` project already references it. It provides an in-memory `IPluginHostServices` and a `PluginHarness` that
loads your DLL into its own load context and creates the plugin through its factory, so unit tests assert against the
real plugin instance — no mocks of the plugin under test, only of its environment.

The TestKit is intentionally pure: no `HttpClient`, no Docker, no Testcontainers, no network. A plugin author can run
`dotnet test` on a laptop without internet.

The scaffolded `tests/` project runs on xUnit v3 (the `xunit.v3.mtp-off` package, which keeps `dotnet test` on VSTest). The
sample below is written for it.

## Public surface

| Type | Purpose |
| --- | --- |
| `PluginHarness` | Loads a plugin DLL by path into a fresh collectible `AssemblyLoadContext`. `LoadFactory(path)` returns the assembly's single `IPluginFactory` and throws `InvalidOperationException` when there is none or more than one. `LoadInstance<T>(path)` creates the single concrete implementation of `T`, for a block or trigger plugin that has no `IPluginFactory` (pass its `IWorkflowBlockFactory` or `ITriggerPluginFactory`). The types it loads need a public parameterless constructor. `StartAsync(path, config, host, instanceId?, ct)` loads the factory, calls `Create` and `StartAsync`, and returns the running `IReevePlugin`. Disposing the harness (`await using`) stops and disposes every plugin it created, also one whose start threw, and unloads its load contexts. A harness is not thread-safe; use one per test. |
| `FakePluginHostServices` | In-memory `IPluginHostServices`. `AuditWriter`, `DeviceEventSink` and `InMemoryIssueRegistry` are the recorders behind `AuditSink`, `DeviceEvents` and `IssueRegistry`; `Cache` is a real memory cache and `DataProtector` returns its input. Gated capabilities are absent, as on a host that granted none: `With<T>(impl)` grants one, with the capability interface as `T` (for example `With<IHttpEgress>(egress)`; a class as `T` throws `ArgumentException`). `GrantedPermissions` is empty and `GrantedDeviceTypes` is `AllTypes` until `WithGrantedPermissions(...)` and `WithGrantedDeviceTypes(...)` set them. `InMemoryObjectStorage` is an `IObjectStorage` the plugin reaches through a granted `IObjectStorageAccess` whose `Storage` returns it, and `InMemoryDeviceMetadata` is an `IPluginDeviceMetadata` to return from the `DeviceMetadata` of a granted `IDeviceReadAccess`. `Reset()` clears the recorders, the issue registry, the cache, the object storage and the grants; dispose the instance after use. |
| `RecordingDeviceEventSink` | Records every call in arrival order: `Discovered`, `Removed`, `StateChanges` (the raw JSON overload), `CanonicalStateChanges` (the typed `CanonicalDevice` overload), `CapabilityChanges`, `AvailabilityChanges` and `DeviceEvents`. `Reset()` clears them. |
| `InMemoryIssueRegistry` | The host's issue registry. `OpenIssues` lists the open issues without a subject, `OpenIssuesBySubject` every open issue, `OpenIssuesFor(code)` the open issues of one code and `ClearedIssues` the cleared ones. `AssertIssueRaised(code[, subject])` returns the open issue and `AssertIssueCleared(code[, subject])` the most recently cleared one, or they throw. Raising and clearing validate the input the way the host registry does and throw `ArgumentException` for what the host refuses; a message over 2000 characters is cut, as on the host. |
| `RecordingAuditWriter` | The plugin's `IPluginAuditSink`. `Entries` holds every `RecordedAuditEntry` (action, entity type and id, actor, metadata, time); `AssertEntry(action)` returns the first match or throws. |

There is no OAuth store in the TestKit: a plugin that uses a gated OAuth capability gets the fake implementation your
test places with `With<T>`.

## Typical test shape

A test beside the scaffolded smoke test, once the plugin's `TriggerResyncAsync` reports devices (the scaffold's
reports none):

```csharp
using Acme.MyWeatherInput;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Acme.MyWeatherInput.Tests;

public sealed class MyWeatherInputTests
{
    [Fact]
    public async Task Reports_its_devices_after_a_resync()
    {
        var dllPath = PluginDllLocator.Resolve(typeof(MyWeatherInputFactory).Assembly);
        await using var harness = new PluginHarness();
        using var host = new FakePluginHostServices();

        var plugin = await harness.StartAsync(
            dllPath,
            new Dictionary<string, string> { ["apiKey"] = "test-key" },
            host);
        var input = Assert.IsAssignableFrom<IInputPlugin>(plugin);

        await input.TriggerResyncAsync(CancellationToken.None);

        Assert.NotEmpty(host.DeviceEventSink.Discovered);
        Assert.Equal(PluginHealthStatus.Healthy, plugin.GetHealth().Status);
    }
}
```

`PluginDllLocator` is the internal helper the scaffolded `tests/SmokeTests.cs` defines, so every test in the project can
use it. It returns the plugin project's own build output, `<plugin>/bin/<configuration>/<tfm>/<name>.dll`, beside the
plugin's `.deps.json`. Copy it if your test project was not created from the template.

Like the host, the harness gives the plugin the test's copies of the assemblies the host shares with plugins
(`Reeve.PluginAbstractions`, `ReeveWorkflow.Abstractions`, `Reeve.Contracts`, `Reeve.Adapters.Protocol` and
`Microsoft.Extensions.Logging.Abstractions`). It resolves the plugin's other dependencies through its `.deps.json` from
the folder it loads the plugin from, and from the test process when that folder lacks them.

## What the TestKit does not mock

- The plugin under test. You always load the real DLL through `PluginHarness`, so the factory, `Create`, `StartAsync`
  and the `IPluginHostServices` injection point are the production ones.
- The tool's pre-flight checks. The harness shares the same five assemblies with the plugin as the host does, but it
  does not check the plugin's references against the host's copies. Run [`reeve-plugindev validate`](plugin-dev-cli.md#validate-run-pre-flight-on-a-manifest--dll-pair-locally) for that check.
- The reload pipeline. Tests against reload behaviour belong in the host's integration tests, not the TestKit. The
  TestKit is for the offline unit-test loop.

## Trust model

Native plugins are trusted code that runs in a pool process. The TestKit is a convenience surface for authors, not a
sandbox — `FakePluginHostServices` enforces no policy on what the plugin under test does with the services it receives.
Authors writing security-sensitive plugins (OAuth-mediated, credential-handling) should still assert on
`RecordingAuditWriter` that the expected audit entries are written at the expected transitions.
