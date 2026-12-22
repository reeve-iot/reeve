using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Api.IntegrationTests.BackendCluster;

internal sealed class ApiSilos
{
    private readonly ConcurrentQueue<string> fatalErrors = new();

    public void AddTo(IWebHostBuilder builder)
    {
        builder.UseSetting(BackendClusterOptions.AdvertisedAddressSetting, "127.0.0.1");
        builder.UseSetting(BackendClusterOptions.SiloPortSetting, SiloPorts.NextSetting());
        builder.ConfigureServices(services => services.AddSingleton(new BackendSiloExtension(
            silo => silo.Services.AddSingleton<IFatalErrorHandler>(new RecordingHandler(fatalErrors)))));
    }

    public void AssertNoneDied()
    {
        if (!fatalErrors.IsEmpty)
        {
            throw new InvalidOperationException(
                $"A silo of this factory ended with a fatal error, which ends the process outside of a test: {string.Join(Environment.NewLine, fatalErrors)}");
        }
    }

    private sealed class RecordingHandler(ConcurrentQueue<string> fatalErrors) : IFatalErrorHandler
    {
        public bool IsUnexpected(Exception exception) => true;

        public void OnFatalException(object? sender, string? context, Exception? exception) =>
            fatalErrors.Enqueue($"{context} {exception}");
    }
}
