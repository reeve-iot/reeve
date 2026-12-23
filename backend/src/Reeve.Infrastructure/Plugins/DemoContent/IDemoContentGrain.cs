using Orleans;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;

namespace Reeve.Infrastructure.Plugins.DemoContent;

[Alias("reeve.demoContent.IDemoContentGrain")]
internal interface IDemoContentGrain : IGrainWithStringKey
{
    const string Home = "home";

    [Alias("Start")]
    Task<DemoContentRun> StartAsync(DemoContentTarget target);

    [Alias("GetLatest")]
    Task<DemoContentRun?> GetLatestAsync();
}
