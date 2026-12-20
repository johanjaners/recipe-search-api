using Npgsql;

namespace RecipeSearch.Tests.Data;

[CollectionDefinition("DisposablePostgres")]
public sealed class DisposablePostgresCollection : ICollectionFixture<DisposablePostgresSetup>;

public sealed class DisposablePostgresSetup : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("RECIPE_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("RECIPE_TEST_POSTGRES is required in CI.");
            }

            return;
        }

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (builder.Host != "127.0.0.1" || builder.Database != "recipe_search_test")
        {
            throw new InvalidOperationException("Tests require the disposable loopback recipe_search_test database.");
        }

        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public", connection);
        await command.ExecuteNonQueryAsync();
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1 FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace
                WHERE e.extname = 'vector' AND n.nspname = 'public')
            """;
        if (await command.ExecuteScalarAsync() is not true)
        {
            throw new InvalidOperationException("The vector extension must be installed in public.");
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;
}
