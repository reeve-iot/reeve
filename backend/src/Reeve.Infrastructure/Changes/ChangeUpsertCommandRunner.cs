using FlexLabs.EntityFrameworkCore.Upsert;
using FlexLabs.EntityFrameworkCore.Upsert.Runners;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Reeve.Infrastructure.Changes;

internal sealed class ChangeUpsertCommandRunner : PostgreSqlUpsertCommandRunner
{
    public override int Run<TEntity>(
        DbContext dbContext, IEntityType entityType, ICollection<TEntity> entities, UpsertCommandArgs<TEntity> commandArgs)
    {
        using var declaration = Declare(dbContext, entityType, entities);
        return base.Run(dbContext, entityType, entities, commandArgs);
    }

    public override ICollection<TEntity> RunAndReturn<TEntity>(
        DbContext dbContext, IEntityType entityType, ICollection<TEntity> entities, UpsertCommandArgs<TEntity> commandArgs)
    {
        using var declaration = Declare(dbContext, entityType, entities);
        return base.RunAndReturn(dbContext, entityType, entities, commandArgs);
    }

    public override async Task<int> RunAsync<TEntity>(
        DbContext dbContext, IEntityType entityType, ICollection<TEntity> entities, UpsertCommandArgs<TEntity> commandArgs,
        CancellationToken cancellationToken)
    {
        using var declaration = Declare(dbContext, entityType, entities);
        return await base.RunAsync(dbContext, entityType, entities, commandArgs, cancellationToken).ConfigureAwait(false);
    }

    public override async Task<ICollection<TEntity>> RunAndReturnAsync<TEntity>(
        DbContext dbContext, IEntityType entityType, ICollection<TEntity> entities, UpsertCommandArgs<TEntity> commandArgs,
        CancellationToken cancellationToken)
    {
        using var declaration = Declare(dbContext, entityType, entities);
        return await base.RunAndReturnAsync(dbContext, entityType, entities, commandArgs, cancellationToken).ConfigureAwait(false);
    }

    private static ChangeDeclarations.Declaration Declare<TEntity>(
        DbContext dbContext, IEntityType entityType, ICollection<TEntity> entities)
        where TEntity : class
    {
        var changes = new ChangeSet();
        foreach (var entity in entities)
        {
            var row = dbContext.Entry(entity);
            ChangeCatalogue.Product.Added(
                entityType,
                property => property is null
                    ? [null]
                    : ChangeCatalogue.Ids(row.Property(property).Metadata, row.Property(property).CurrentValue),
                changes,
                column => [row.Property(column).CurrentValue]);
        }

        return dbContext.DeclareWrite(changes);
    }
}
