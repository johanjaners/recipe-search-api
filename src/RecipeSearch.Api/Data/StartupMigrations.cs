using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace RecipeSearch.Api.Data;

public static class StartupMigrations
{
    private const string LastAutomaticMigration = "20261212121859_AddAiAttemptQuota";

    public static async Task ApplyAsync(RecipeDbContext dbContext, CancellationToken cancellationToken = default)
    {
        var applied = await dbContext.Database.GetAppliedMigrationsAsync(cancellationToken);
        if (!applied.Contains(LastAutomaticMigration, StringComparer.Ordinal))
        {
            await dbContext.GetService<IMigrator>().MigrateAsync(LastAutomaticMigration, cancellationToken);
        }
    }
}
