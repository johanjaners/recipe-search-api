using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace RecipeSearch.Api.Data;

public static class StartupMigrations
{
    private const string LastAutomaticMigration = "20261212121859_AddAiAttemptQuota";

    public static async Task ApplyAsync(RecipeDbContext dbContext, CancellationToken cancellationToken = default)
    {
        var historyRepository = dbContext.GetService<IHistoryRepository>();
        await historyRepository.CreateIfNotExistsAsync(cancellationToken);

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        using var migrationLock = await historyRepository.AcquireDatabaseLockAsync(cancellationToken);

        var applied = await dbContext.Database.GetAppliedMigrationsAsync(cancellationToken);
        if (applied.Any(migration =>
                string.CompareOrdinal(migration, LastAutomaticMigration) > 0))
        {
            if (!applied.Contains(LastAutomaticMigration, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    "The migration history contains a later migration but is missing the automatic migration boundary.");
            }

            await transaction.CommitAsync(cancellationToken);
            return;
        }

        if (!applied.Contains(LastAutomaticMigration, StringComparer.Ordinal))
        {
            await dbContext.GetService<IMigrator>().MigrateAsync(LastAutomaticMigration, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
