using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class StorageTests(NativeBuild build) : BehaviourTests(build)
{
    private const string Config = """{"instanceId":"44444444-4444-4444-4444-444444444444","config":{"host":"bridge"},"sensitiveFieldNames":["host"],"updatedAtUtc":"2026-01-02T03:04:05+00:00"}""";
    private const string Metadata = """{"metadata":{"key":"log","sizeBytes":12,"createdUtc":"2026-01-02T03:04:05+00:00","updatedUtc":"2026-01-03T03:04:05+00:00"}}""";
    private const string Handle = "55555555-5555-5555-5555-555555555555";

    [Theory]
    [InlineData("settings.config.get", """{"instanceId":"44444444-4444-4444-4444-444444444444"}""", """{"config":{"host":"bridge"}}""")]
    [InlineData("settings.config.save", Config, "{}")]
    [InlineData("settings.config.save", """{"instanceId":"44444444-4444-4444-4444-444444444444","config":{}}""", "{}")]
    [InlineData("settings.config.delete", """{"instanceId":"44444444-4444-4444-4444-444444444444"}""", "{}")]
    [InlineData("settings.value.get", """{"integrationKey":"suite","settingKey":"level"}""", """{"value":{"max":3,"names":["ö"]}}""")]
    [InlineData("settings.value.get", """{"integrationKey":"suite","settingKey":"level"}""", """{"value":null}""")]
    [InlineData("settings.value.save", """{"integrationKey":"suite","settingKey":"level","value":[1,null,"x"]}""", "{}")]
    [InlineData("settings.value.save", """{"integrationKey":"suite","settingKey":"level","value":null,"updatedAtUtc":"2026-01-02T03:04:05+00:00"}""", "{}")]
    [InlineData("cache.get", """{"key":"k"}""", """{"value":"v"}""")]
    [InlineData("cache.get", """{"key":"k"}""", """{"value":null}""")]
    [InlineData("cache.get_delete", """{"key":"k"}""", """{"value":"v"}""")]
    [InlineData("cache.set", """{"key":"k","value":"v"}""", "{}")]
    [InlineData("cache.set", """{"key":"k","value":"v","ttlMs":1500}""", "{}")]
    [InlineData("cache.try_set", """{"key":"k","value":"v","ttlMs":1500}""", """{"set":true}""")]
    [InlineData("cache.remove", """{"key":"k"}""", "{}")]
    [InlineData("storage.exists", """{"key":"log"}""", """{"value":true}""")]
    [InlineData("storage.metadata", """{"key":"log"}""", Metadata)]
    [InlineData("storage.metadata", """{"key":"log"}""", """{"metadata":null}""")]
    [InlineData("storage.delete", """{"key":"log"}""", """{"value":false}""")]
    [InlineData("storage.limits", "{}", """{"maxObjectSizeBytes":52428800}""")]
    [InlineData("storage.put", """{"key":"log","data":"AQID","sensitive":true}""", "{}")]
    [InlineData("data.protect", """{"data":"AQID"}""", """{"data":"BAUG"}""")]
    [InlineData("data.unprotect", """{"data":"BAUG"}""", """{"data":"AQID"}""")]
    public async Task A_store_answers_like_the_one_of_a_net_plugin(string operation, string request, string answer) =>
        (await SameAsync(async plugin =>
        {
            await StartAsync(plugin);
            AnswerEverything(plugin, answer);
            (await plugin.HostAsync(operation, request))!.Status.Should().Be(200);
        })).Should().ContainSingle(line => line.StartsWith("host ") && !line.StartsWith("host host.device"));

    [Theory]
    [InlineData("settings.value.get", """{"integrationKey":"suite","settingKey":"level"}""", NativeServices.Settings)]
    [InlineData("cache.get", """{"key":"k"}""", NativeServices.Cache)]
    [InlineData("storage.exists", """{"key":"log"}""", NativeServices.Storage)]
    public async Task A_store_the_plugin_was_not_given_does_not_exist(string operation, string request, string service) =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.HostAsync(operation, request);
        })).Should().Contain(line => line.Contains(NativeErrorCodes.ServiceUnavailable) && line.Contains(service));

    [Theory]
    [InlineData("storage.exists", """{"key":"log"}""", StorageFaultCodes.MigrationInProgress, NativeErrorCodes.StorageMigrating)]
    [InlineData("storage.put", """{"key":"log","data":"AQID"}""", StorageFaultCodes.Unavailable, NativeErrorCodes.StorageUnavailable)]
    [InlineData("storage/read", "{}", StorageFaultCodes.Unavailable, NativeErrorCodes.StorageUnavailable)]
    [InlineData("storage/write", "{}", StorageFaultCodes.MigrationInProgress, NativeErrorCodes.StorageMigrating)]
    [InlineData("data.unprotect", """{"data":"AQID"}""", HostFaultCodes.CryptographyFailed, NativeErrorCodes.CryptographyFailed)]
    [InlineData("settings.config.get", """{"instanceId":"44444444-4444-4444-4444-444444444444"}""", HostFaultCodes.ArgumentInvalid, NativeErrorCodes.InvalidArgument)]
    public async Task A_failure_of_the_host_keeps_its_kind_and_text(string operation, string request, string fault, string code) =>
        (await SameAsync(async plugin =>
        {
            await StartAsync(plugin);
            foreach (var target in Targets)
            {
                plugin.Host.Answer(target, _ => throw new PoolCallException(fault, "The host says no."));
            }

            await (operation.StartsWith("storage/") ? plugin.HttpAsync($"/{operation}") : plugin.HostAsync(operation, request));
        })).Should().Contain(line => line.Contains(code) && line.Contains("The host says no."));

    [Fact]
    public async Task An_object_is_read_chunk_by_chunk() =>
        (await SameAsync(async plugin =>
        {
            await StartAsync(plugin);
            plugin.Host.Answer(StorageTargets.ReadOpen, _ => Json($$"""{"found":true,"handleId":"{{Handle}}","length":9,"data":"AAEC","end":false}"""));
            Script(plugin, StorageTargets.ReadNext, """{"data":"AwQF","end":false}""", """{"data":"BgcI","end":true}""");
            await plugin.HttpAsync("/storage/read");
        })).Should().Contain(line => line.Contains("AAECAwQFBgcI"));

    [Theory]
    [InlineData("""{"found":true,"handleId":null,"length":3,"data":"AAEC","end":true}""", "AAEC")]
    [InlineData("""{"found":false,"handleId":null,"length":null,"data":"","end":true}""", "nothing")]
    public async Task An_object_of_one_chunk_and_no_object_need_no_handle(string answer, string body) =>
        (await SameAsync(async plugin =>
        {
            await StartAsync(plugin);
            plugin.Host.Answer(StorageTargets.ReadOpen, _ => Json(answer));
            await plugin.HttpAsync("/storage/read");
        })).Should().Contain(line => line.StartsWith("answer") && line.Contains(body));

    [Theory]
    [InlineData("read-first", StorageTargets.ReadOpen, $$"""{"found":true,"handleId":"{{Handle}}","length":9,"data":"AAEC","end":false}""")]
    [InlineData("list-first", StorageTargets.ListOpen, $$"""{"handleId":"{{Handle}}","keys":["logs/1"],"end":false}""")]
    [InlineData("write-given-up", StorageTargets.WriteOpen, $$"""{"handleId":"{{Handle}}"}""")]
    public async Task A_transfer_given_up_half_way_is_closed(string play, string target, string answer) =>
        (await SameAsync(async plugin =>
        {
            await StartAsync(plugin);
            plugin.Host.Answer(target, _ => Json(answer));
            (await plugin.HttpAsync($"/storage/{play}"))!.Status.Should().Be(200);
        })).Should().ContainSingle(line => line.StartsWith($"host {StorageTargets.Close} ") && line.Contains(Handle));

    [Fact]
    public async Task An_object_is_written_chunk_by_chunk_and_committed()
    {
        var lines = await SameAsync(async plugin =>
        {
            await StartAsync(plugin);
            plugin.Host.Answer(StorageTargets.WriteOpen, _ => Json($$"""{"handleId":"{{Handle}}"}"""));
            await plugin.HttpAsync("/storage/write");
        });

        lines.Count(line => line.StartsWith($"host {StorageTargets.WriteChunk} ")).Should().Be(3);
        lines.Should().ContainSingle(line => line.StartsWith($"host {StorageTargets.WriteCommit} "));
        lines.Should().NotContain(line => line.StartsWith($"host {StorageTargets.Close} "));
    }

    [Fact]
    public async Task Keys_are_listed_page_by_page() =>
        (await SameAsync(async plugin =>
        {
            await StartAsync(plugin);
            plugin.Host.Answer(StorageTargets.ListOpen, _ => Json($$"""{"handleId":"{{Handle}}","keys":["logs/1","logs/2"],"end":false}"""));
            Script(plugin, StorageTargets.ListNext, """{"handleId":null,"keys":["logs/3"],"end":true}""");
            await plugin.HttpAsync("/storage/list");
        })).Should().Contain(line => line.Contains("logs/1 logs/2 logs/3"));

    [Fact]
    public async Task A_handle_the_host_closed_says_so_and_is_gone()
    {
        await using var plugin = await StartedAsync();
        plugin.Host.Answer(StorageTargets.ReadNext, _ => throw new PoolCallException(HandleCodes.Unknown, "No such handle."));

        var closed = await plugin.HostAsync("storage.read.next", $$"""{"handleId":"{{Handle}}"}""");
        await plugin.HostAsync("storage.read.next", $$"""{"handleId":"{{Handle}}"}""");

        closed!.Body.Should().StartWith(NativeErrorCodes.StorageHandleClosed);
        plugin.Lines.Should().ContainSingle(line => line.StartsWith($"host {StorageTargets.ReadNext} "));
    }

    [Fact]
    public async Task A_busy_handle_stays_open()
    {
        await using var plugin = await StartedAsync();
        plugin.Host.Answer(StorageTargets.ReadNext, _ => throw new PoolCallException(HandleCodes.Busy, "One at a time."));
        var busy = await plugin.HostAsync("storage.read.next", $$"""{"handleId":"{{Handle}}"}""");
        plugin.Host.Answer(StorageTargets.ReadNext, _ => Json("""{"data":"AwQF","end":true}"""));

        var next = await plugin.HostAsync("storage.read.next", $$"""{"handleId":"{{Handle}}"}""");

        busy!.Body.Should().Be($"{NativeErrorCodes.InvalidOperation}: One at a time.");
        next!.Status.Should().Be(200);
    }

    [Fact]
    public async Task A_reached_limit_of_uploads_is_named_with_its_details()
    {
        await using var plugin = await StartedAsync();
        plugin.Host.Answer(StorageTargets.WriteOpen, _ => throw HostLimitRefusal.Reached(HostLimitResources.Uploads, 4));

        (await plugin.HttpAsync("/storage/write-refused"))!.Body.Should().Be("""LIMIT_REACHED: The binding reached its limit of 4 uploads. {"limit":4,"resource":"uploads"}""");
    }

    [Theory]
    [InlineData("storage.read.next", """{"handleId":"66666666-6666-6666-6666-666666666666"}""")]
    [InlineData("storage.list.next", """{"handleId":"66666666-6666-6666-6666-666666666666"}""")]
    [InlineData("storage.write.chunk", """{"handleId":"66666666-6666-6666-6666-666666666666","data":"AQID"}""")]
    [InlineData("storage.write.commit", """{"handleId":"66666666-6666-6666-6666-666666666666"}""")]
    public async Task A_handle_that_was_never_given_is_refused(string operation, string request)
    {
        await using var plugin = await StartedAsync();

        (await plugin.HostAsync(operation, request))!.Body.Should().StartWith(NativeErrorCodes.StorageHandleClosed);
    }

    [Fact]
    public async Task What_an_instance_left_open_is_closed_when_it_ends()
    {
        await using var plugin = await StartedAsync();

        await plugin.StopAsync();
        await plugin.DisposeInstanceAsync();

        await plugin.WaitForAsync($"host {StorageTargets.Close} ");
        plugin.Lines.Should().ContainSingle(line => line.StartsWith($"host {StorageTargets.Close} ") && line.Contains(Handle));
    }

    private static IEnumerable<string> Targets =>
    [
        SettingsTargets.ConfigGet, SettingsTargets.ConfigSave, SettingsTargets.ConfigDelete, SettingsTargets.ValueGet, SettingsTargets.ValueSave,
        CacheTargets.Get, CacheTargets.GetDelete, CacheTargets.Set, CacheTargets.TrySet, CacheTargets.Remove,
        StorageTargets.Exists, StorageTargets.Metadata, StorageTargets.Delete, StorageTargets.Limits, StorageTargets.Put, StorageTargets.ReadOpen, StorageTargets.WriteOpen,
        BaselineTargets.Protect, BaselineTargets.Unprotect,
    ];

    private static object Json(string json) => JsonElement.Parse(json);

    private static void AnswerEverything(Side plugin, string answer)
    {
        foreach (var target in Targets)
        {
            plugin.Host.Answer(target, _ => Json(answer));
        }
    }

    private static void Script(Side plugin, string target, params string[] answers)
    {
        var left = new Queue<string>(answers);
        plugin.Host.Answer(target, _ => Json(left.Dequeue()));
    }

    private static Task StartAsync(Side plugin)
    {
        plugin.Facades = [HostFacades.Settings, HostFacades.Cache, HostFacades.Storage];
        return plugin.StartAsync();
    }

    private async Task<NativeSide> StartedAsync()
    {
        var plugin = await StartNativeAsync();
        await StartAsync(plugin);
        plugin.Host.Answer(StorageTargets.ReadOpen, _ => Json($$"""{"found":true,"handleId":"{{Handle}}","length":9,"data":"AAEC","end":false}"""));
        (await plugin.HostAsync("storage.read.open", """{"key":"log"}"""))!.Status.Should().Be(200);
        return plugin;
    }
}
