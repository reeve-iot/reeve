using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

internal static class StartedHosts
{
    public static HostStartMoment StartedNow(TimeProvider time) => Create(time, new CancellationToken(canceled: true));

    public static HostStartMoment NotStarted(TimeProvider time) => Create(time, CancellationToken.None);

    private static HostStartMoment Create(TimeProvider time, CancellationToken applicationStarted)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(applicationStarted);
        var moment = new HostStartMoment(lifetime, time);
        _ = moment.StartAsync(CancellationToken.None);
        return moment;
    }
}
