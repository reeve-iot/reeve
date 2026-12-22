using Microsoft.EntityFrameworkCore;
using Reeve.Application.Blueprints;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Blueprints;

public sealed class BlueprintValidationStep(ReeveDbContext dbContext, IBlueprintRepositoryService blueprints) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var home = await dbContext.Homes.AsNoTracking()
            .OrderBy(entity => entity.CreatedAtUtc).ThenBy(entity => entity.Id)
            .FirstOrDefaultAsync(stop).ConfigureAwait(false);
        await blueprints.ValidateAllInstallationsAsync(Guid.Empty, home?.Id ?? Guid.Empty, stop).ConfigureAwait(false);
        return new StepOutcome.Done();
    }
}
