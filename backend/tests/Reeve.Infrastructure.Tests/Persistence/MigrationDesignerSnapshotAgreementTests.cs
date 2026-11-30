using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class MigrationDesignerSnapshotAgreementTests
{
    private const string ModelOnly = "Host=localhost;Database=model-only;Username=none;Password=none";

    private static ReeveDbContext Context()
        => new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(ModelOnly).Options);

    private static IRelationalModel Relational(ReeveDbContext context, IModel model)
    {
        if (model is IMutableModel mutable)
        {
            model = mutable.FinalizeModel();
        }

        return context.GetService<IModelRuntimeInitializer>()
            .Initialize(model, designTime: true, validationLogger: null)
            .GetRelationalModel();
    }

    private static IReadOnlyList<(string Id, Migration Migration, IRelationalModel Model)> MigrationsInOrder(
        ReeveDbContext context)
    {
        var assembly = context.GetService<IMigrationsAssembly>();
        var provider = context.GetService<IDatabaseProvider>().Name;

        return assembly.Migrations
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry =>
            {
                var migration = assembly.CreateMigration(entry.Value, provider);
                return (entry.Key, migration, Relational(context, migration.TargetModel));
            })
            .ToList();
    }

    [Fact]
    public void The_newest_migration_records_the_same_model_as_the_committed_snapshot()
    {
        using var context = Context();
        var snapshotFile = nameof(ReeveDbContext) + "ModelSnapshot.cs";

        var newest = MigrationsInOrder(context).Last();
        var snapshotModel = context.GetService<IMigrationsAssembly>().ModelSnapshot?.Model;
        snapshotModel.Should().NotBeNull($"{snapshotFile} must be committed");

        var differ = context.GetService<IMigrationsModelDiffer>();
        var snapshot = Relational(context, snapshotModel!);
        var designer = newest.Model;

        differ.GetDifferences(snapshot, designer).Should().BeEmpty(
            $"{newest.Id}.Designer.cs is the newest migration, so its embedded model must equal " +
            $"{snapshotFile}. Regenerate the Designer rather than editing the snapshot.");
        differ.GetDifferences(designer, snapshot).Should().BeEmpty(
            $"{newest.Id}.Designer.cs must not record anything the committed snapshot lacks.");
    }

    [Fact]
    public void No_migration_forgets_a_change_an_earlier_migration_already_made()
    {
        using var context = Context();
        var differ = context.GetService<IMigrationsModelDiffer>();
        var migrations = MigrationsInOrder(context);

        var complaints = new List<string>();

        for (var from = 0; from < migrations.Count - 1; from++)
        {
            for (var to = from + 1; to < migrations.Count; to++)
            {
                var (fromId, _, fromModel) = migrations[from];
                var (toId, _, toModel) = migrations[to];

                var implied = differ.GetDifferences(fromModel, toModel);

                var impliedDrops = implied.Where(IsDestructive).Select(Describe).ToList();
                var declaredDrops = migrations.Skip(from + 1).Take(to - from)
                    .SelectMany(entry => entry.Migration.UpOperations)
                    .Where(IsDestructive).Select(Describe).ToList();

                var unexplained = impliedDrops.Except(declaredDrops, StringComparer.Ordinal).ToList();
                if (unexplained.Count > 0)
                {
                    complaints.Add(
                        $"{toId}.Designer.cs looks stale: a script from {fromId} to {toId} would emit " +
                        $"{string.Join(", ", unexplained)}, which no migration in that range asks for. " +
                        "Its embedded model was scaffolded without an earlier migration's change — regenerate it.");
                }
            }
        }

        complaints.Should().BeEmpty(because: string.Join(Environment.NewLine, complaints));
    }

    private static bool IsDestructive(MigrationOperation operation) => operation
        is DropColumnOperation or DropTableOperation or DropIndexOperation or DropSchemaOperation
        or DropForeignKeyOperation or DropPrimaryKeyOperation or DropUniqueConstraintOperation
        or DropCheckConstraintOperation or DropSequenceOperation;

    private static string Describe(MigrationOperation operation) => operation switch
    {
        DropColumnOperation drop => $"DROP COLUMN {drop.Table}.{drop.Name}",
        DropTableOperation drop => $"DROP TABLE {drop.Name}",
        DropIndexOperation drop => $"DROP INDEX {drop.Table}.{drop.Name}",
        DropForeignKeyOperation drop => $"DROP FK {drop.Table}.{drop.Name}",
        DropPrimaryKeyOperation drop => $"DROP PK {drop.Table}.{drop.Name}",
        DropUniqueConstraintOperation drop => $"DROP UNIQUE {drop.Table}.{drop.Name}",
        DropCheckConstraintOperation drop => $"DROP CHECK {drop.Table}.{drop.Name}",
        DropSequenceOperation drop => $"DROP SEQUENCE {drop.Name}",
        DropSchemaOperation drop => $"DROP SCHEMA {drop.Name}",
        _ => operation.GetType().Name,
    };
}
