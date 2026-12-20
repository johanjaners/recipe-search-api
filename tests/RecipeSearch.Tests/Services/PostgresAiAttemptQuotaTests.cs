using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector.EntityFrameworkCore;
using RecipeSearch.Api.Data;
using RecipeSearch.Tests.Data;

namespace RecipeSearch.Tests.Services;

public sealed class DisposablePostgresFactAttribute : FactAttribute
{
    public DisposablePostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RECIPE_TEST_POSTGRES")) &&
            !string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = "Set RECIPE_TEST_POSTGRES to a disposable local recipe_search_test database.";
        }
    }
}

[Collection("DisposablePostgres")]
public class PostgresAiAttemptQuotaTests
{
    [DisposablePostgresFact]
    public async Task Quota_IsAtomicAcrossInstances_AndResetsOnlyForANewerUtcDay()
    {
        var connectionString = Environment.GetEnvironmentVariable("RECIPE_TEST_POSTGRES")
            ?? throw new InvalidOperationException("RECIPE_TEST_POSTGRES is required in CI.");
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (builder.Host != "127.0.0.1" || builder.Database != "recipe_search_test")
        {
            throw new InvalidOperationException("The quota test requires the disposable loopback recipe_search_test database.");
        }

        var schema = $"ai_quota_test_{Guid.NewGuid():N}";
        await using var admin = NpgsqlDataSource.Create(builder.ConnectionString);
        await using (var createSchema = admin.CreateCommand($"CREATE SCHEMA \"{schema}\""))
        {
            await createSchema.ExecuteNonQueryAsync();
        }

        try
        {
            builder.SearchPath = $"{schema},public";
            builder.MaxPoolSize = 8;
            await using var source = NpgsqlDataSource.Create(builder.ConnectionString);
            await using var secondSource = NpgsqlDataSource.Create(builder.ConnectionString);
            var options = new DbContextOptionsBuilder<RecipeDbContext>()
                .UseNpgsql(source, postgres => postgres.UseVector())
                .Options;
            await using (var db = new RecipeDbContext(options))
            {
                await db.Database.MigrateAsync();
            }

            var firstInstance = new PostgresAiAttemptQuota(source, 100);
            var secondInstance = new PostgresAiAttemptQuota(secondSource, 100);
            var attempts = Enumerable.Range(0, 125)
                .Select(index => (index % 2 == 0 ? firstInstance : secondInstance)
                    .TryAcquireAsync(CancellationToken.None));
            var results = await Task.WhenAll(attempts);
            Assert.Equal(100, results.Count(granted => granted));
            Assert.False(await firstInstance.TryAcquireAsync(CancellationToken.None));

            await using (var lockedConnection = await source.OpenConnectionAsync())
            await using (var transaction = await lockedConnection.BeginTransactionAsync())
            {
                await using var holdLock = new NpgsqlCommand(
                    """SELECT 1 FROM "AiAttemptQuotas" WHERE "Id" = 1 FOR UPDATE""",
                    lockedConnection, transaction);
                await holdLock.ExecuteNonQueryAsync();
                using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    secondInstance.TryAcquireAsync(cancellation.Token));
                await transaction.RollbackAsync();
            }
            await using (var count = source.CreateCommand("""SELECT "Attempts" FROM "AiAttemptQuotas" WHERE "Id" = 1"""))
            {
                Assert.Equal(100, (int)(await count.ExecuteScalarAsync())!);
            }

            await using (var rollover = source.CreateCommand("""
                UPDATE "AiAttemptQuotas"
                SET "UtcDay" = (CURRENT_TIMESTAMP AT TIME ZONE 'UTC')::date - 1
                WHERE "Id" = 1
                """))
            {
                await rollover.ExecuteNonQueryAsync();
            }
            Assert.True(await secondInstance.TryAcquireAsync(CancellationToken.None));

            var reducedLimit = new PostgresAiAttemptQuota(source, 1);
            Assert.False(await reducedLimit.TryAcquireAsync(CancellationToken.None));

            await using (var futureDay = source.CreateCommand("""
                UPDATE "AiAttemptQuotas"
                SET "UtcDay" = (CURRENT_TIMESTAMP AT TIME ZONE 'UTC')::date + 1, "Attempts" = 100
                WHERE "Id" = 1
                """))
            {
                await futureDay.ExecuteNonQueryAsync();
            }
            Assert.False(await firstInstance.TryAcquireAsync(CancellationToken.None));
        }
        finally
        {
            await using var dropSchema = admin.CreateCommand($"DROP SCHEMA \"{schema}\" CASCADE");
            await dropSchema.ExecuteNonQueryAsync();
        }
    }
}
