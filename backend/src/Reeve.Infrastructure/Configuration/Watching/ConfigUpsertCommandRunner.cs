using FlexLabs.EntityFrameworkCore.Upsert;
using FlexLabs.EntityFrameworkCore.Upsert.Runners;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Reeve.Infrastructure.Configuration.Watching;

internal sealed class ConfigUpsertCommandRunner : PostgreSqlUpsertCommandRunner
{
    public override int Run<TEntity>(
        DbContext dbContext, IEntityType entityType, ICollection<TEntity> entities, UpsertCommandArgs<TEntity> commandArgs)
    {
        using var declaration = Declare(dbContext, entityType);
        return base.Run(dbContext, entityType, entities, commandArgs);
    }

    public override ICollection<TEntity> RunAndReturn<TEntity>(
        DbContext dbContext, IEntityType entityType, ICollection<TEntity> entities, UpsertCommandArgs<TEntity> commandArgs)
    {
        using var declaration = Declare(dbContext, entityType);
        return base.RunAndReturn(dbContext, entityType, entities, commandArgs);
    }

    public override async Task<int> RunAsync<TEntity>(
        DbContext dbContext, IEntityType entityType, ICollection<TEntity> entities, UpsertCommandArgs<TEntity> commandArgs,
        CancellationToken cancellationToken)
    {
        using var declaration = Declare(dbContext, entityType);
        return await base.RunAsync(dbContext, entityType, entities, commandArgs, cancellationToken).ConfigureAwait(false);
    }

    public override async Task<ICollection<TEntity>> RunAndReturnAsync<TEntity>(
        DbContext dbContext, IEntityType entityType, ICollection<TEntity> entities, UpsertCommandArgs<TEntity> commandArgs,
        CancellationToken cancellationToken)
    {
        using var declaration = Declare(dbContext, entityType);
        return await base.RunAndReturnAsync(dbContext, entityType, entities, commandArgs, cancellationToken).ConfigureAwait(false);
    }

    private static ConfigWriteDeclarations.Declaration Declare(DbContext dbContext, IEntityType entityType) =>
        dbContext.DeclareConfigWrite([.. ConfigTables.OfRow(entityType)]);
}
