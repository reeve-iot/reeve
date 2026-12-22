using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Generations;

internal interface IGenerationView
{
    void Observe(IGeneration generation);
}
