using Microsoft.Extensions.DependencyInjection;
using Orleans.BroadcastChannel;
using Orleans.Hosting;

namespace Reeve.Infrastructure.BusinessEvents;

internal static class BusinessEventChannel
{
    public const string Name = "reeve.business-events";

    private const string Key = "home";

    public static void Add(ISiloBuilder silo) =>
        silo.AddBroadcastChannel(Name, options => options.FireAndForgetDelivery = false);

    public static IBroadcastChannelWriter<TItem> Writer<TItem>(IServiceProvider silo) =>
        silo.GetRequiredKeyedService<IBroadcastChannelProvider>(Name).GetChannelWriter<TItem>(ChannelId.Create(Name, Key));
}
