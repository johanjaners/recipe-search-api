using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using RecipeSearch.Api.Data;
using RecipeSearch.Domain.Models;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Tests.Data;

public sealed class DisposablePgvectorFactAttribute : FactAttribute
{
    public DisposablePgvectorFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RECIPE_TEST_POSTGRES")) &&
            !string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = "Set RECIPE_TEST_POSTGRES to a disposable local pgvector-enabled recipe_search_test database.";
        }
    }
}

public sealed class RecipeVectorSearchTests
{
    [DisposablePgvectorFact]
    public async Task Migration_IsAdditive_AndCanBeRolledBackAndReapplied()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = fixture.CreateDbContext();
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync("20261212121859_AddAiAttemptQuota");
        db.Recipes.Add(CreateRecipe("preserved", "Existing recipe", "rice"));
        await db.SaveChangesAsync();

        await migrator.MigrateAsync();
        db.ChangeTracker.Clear();
        Assert.Equal("Existing recipe", await db.Recipes
            .Where(recipe => recipe.Id == "preserved")
            .Select(recipe => recipe.Name)
            .SingleAsync());

        await migrator.MigrateAsync("20261212121859_AddAiAttemptQuota");
        Assert.Equal("Existing recipe", await db.Recipes
            .Where(recipe => recipe.Id == "preserved")
            .Select(recipe => recipe.Name)
            .SingleAsync());
        Assert.True(await fixture.ExtensionExistsAsync());
        Assert.False(await fixture.TableExistsAsync("RecipeEmbeddings"));

        await migrator.MigrateAsync();
        db.ChangeTracker.Clear();
        Assert.Equal("Existing recipe", await db.Recipes
            .Where(recipe => recipe.Id == "preserved")
            .Select(recipe => recipe.Name)
            .SingleAsync());
        Assert.True(await fixture.TableExistsAsync("RecipeEmbeddings"));
    }

    [DisposablePgvectorFact]
    public async Task ExactCosineSearch_OrdersDistancesAndTies_AndRejectsOtherModels()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = fixture.CreateDbContext();
        var recipes = new[]
        {
            CreateRecipe("a", "exact", "fish"),
            CreateRecipe("b", "tie one", "fish"),
            CreateRecipe("c", "tie two", "fish"),
            CreateRecipe("d", "orthogonal", "fish"),
            CreateRecipe("e", "opposite", "fish")
        };
        db.Recipes.AddRange(recipes);
        db.RecipeEmbeddings.AddRange(
            Embedding("a", [1f, 0f]),
            Embedding("b", [1f, 1f]),
            Embedding("c", [2f, 2f]),
            Embedding("d", [0f, 1f]),
            Embedding("e", [-1f, 0f]));
        await db.SaveChangesAsync();

        var queryValues = new[] { 1f, 0f };
        var generator = new FakeEmbeddingGenerator(ModelId, queryValues);
        var search = new RecipeVectorSearch(db, generator);
        var results = await search.SearchAsync(new InterpretedQuery
        {
            Ingredients = ["fish"],
            TranslatedQuery = "fish"
        });

        Assert.Equal(["a", "b", "c", "d", "e"], results.Select(result => result.Recipe.Id));
        Assert.Equal(0d, results[0].Distance, 6);
        Assert.Equal(IndependentCosineDistance(queryValues, [1f, 1f]), results[1].Distance, 6);
        Assert.Equal(results[1].Distance, results[2].Distance, 6);
        Assert.Equal(1d, results[3].Distance, 6);
        Assert.Equal(2d, results[4].Distance, 6);

        db.RecipeEmbeddings.Add(Embedding("wrong-model", [1f, 0f], modelId: "another-deployment"));
        db.Recipes.Add(CreateRecipe("wrong-model", "Incompatible", "fish"));
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => search.SearchAsync(new InterpretedQuery
        {
            Ingredients = ["fish"],
            TranslatedQuery = "fish"
        }));
    }

    [DisposablePgvectorFact]
    public async Task Backfill_IsBoundedRetryableAndIdempotent()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = fixture.CreateDbContext();
        var recipes = new[]
        {
            CreateRecipe("001", "Fish curry", "fish", "coconut milk"),
            CreateRecipe("002", "Grilled fish", "fish", "lemon"),
            CreateRecipe("003", "Chicken rice", "chicken", "rice")
        };
        db.Recipes.AddRange(recipes);
        await db.SaveChangesAsync();

        var generator = new FakeEmbeddingGenerator(ModelId, [1f, 2f], transientFailures: 1);
        var backfill = new RecipeEmbeddingBackfill(db, generator, TimeSpan.FromSeconds(2));
        var firstRun = await backfill.RunAsync(recipes, maxInputs: 4, batchSize: 2, maxConcurrency: 1);

        Assert.Equal(3, firstRun.EmbeddedRecipes);
        Assert.Equal(4, firstRun.ProviderInputs);
        Assert.Equal(4, generator.Calls);

        var repeatRun = await backfill.RunAsync(recipes, maxInputs: 3, batchSize: 2, maxConcurrency: 1);
        Assert.Equal(0, repeatRun.EmbeddedRecipes);
        Assert.Equal(3, repeatRun.SkippedRecipes);
        Assert.Equal(4, generator.Calls);

        var updated = CreateRecipe("002", "Grilled salmon", "salmon", "lemon");
        var changedRun = await backfill.RunAsync([updated], maxInputs: 1, maxConcurrency: 1);
        Assert.Equal(1, changedRun.EmbeddedRecipes);
        Assert.Equal(5, generator.Calls);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            backfill.RunAsync(recipes, maxInputs: 2));
        var overLimit = Enumerable.Range(0, RecipeEmbeddingBackfill.MaximumInputsPerRun + 1)
            .Select(index => CreateRecipe($"limit-{index:D4}", "Fixture recipe", "rice"))
            .ToArray();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            backfill.RunAsync(overLimit, maxInputs: overLimit.Length));
    }

    [DisposablePgvectorFact]
    public async Task Backfill_TimeoutDoesNotCommitPartialBatch()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = fixture.CreateDbContext();
        var recipes = new[]
        {
            CreateRecipe("timeout-001", "Fish curry", "fish"),
            CreateRecipe("timeout-002", "Chicken rice", "chicken")
        };
        db.Recipes.AddRange(recipes);
        await db.SaveChangesAsync();

        var generator = new SlowEmbeddingGenerator();
        var backfill = new RecipeEmbeddingBackfill(db, generator, TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAsync<TimeoutException>(() => backfill.RunAsync(
            recipes,
            maxInputs: 4,
            batchSize: 2,
            maxConcurrency: 1));
        Assert.Empty(await db.RecipeEmbeddings.ToListAsync());
        Assert.Equal(2, generator.Calls);
    }

    [DisposablePgvectorFact]
    public async Task Backfill_CallerCancellationPropagatesWithoutSavingTheBatch()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = fixture.CreateDbContext();
        var recipes = new[]
        {
            CreateRecipe("cancel-001", "Fish curry", "fish"),
            CreateRecipe("cancel-002", "Chicken rice", "chicken")
        };
        db.Recipes.AddRange(recipes);
        await db.SaveChangesAsync();

        var generator = new SlowEmbeddingGenerator();
        var backfill = new RecipeEmbeddingBackfill(db, generator, TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backfill.RunAsync(
            recipes,
            maxInputs: 4,
            batchSize: 2,
            maxConcurrency: 1,
            cancellationToken: cancellation.Token));
        Assert.Empty(await db.RecipeEmbeddings.ToListAsync());
        Assert.Equal(1, generator.Calls);
    }

    [DisposablePgvectorFact]
    public async Task Backfill_ProviderFailureKeepsCommittedBatchesAndCanResume()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = fixture.CreateDbContext();
        var recipes = new[]
        {
            CreateRecipe("resume-001", "Fish curry", "fish"),
            CreateRecipe("resume-002", "Chicken rice", "chicken"),
            CreateRecipe("resume-003", "Tomato soup", "tomato")
        };
        db.Recipes.AddRange(recipes);
        await db.SaveChangesAsync();

        var failingGenerator = new FakeEmbeddingGenerator(ModelId, [1f, 2f], permanentFailureCall: 2);
        var failingBackfill = new RecipeEmbeddingBackfill(db, failingGenerator);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failingBackfill.RunAsync(
            recipes,
            maxInputs: 3,
            batchSize: 1,
            maxConcurrency: 1));
        db.ChangeTracker.Clear();
        Assert.Equal(["resume-001"], await db.RecipeEmbeddings
            .Select(embedding => embedding.RecipeId)
            .ToListAsync());

        var resumedGenerator = new FakeEmbeddingGenerator(ModelId, [1f, 2f]);
        var resumed = await new RecipeEmbeddingBackfill(db, resumedGenerator).RunAsync(
            recipes,
            maxInputs: 3,
            batchSize: 1,
            maxConcurrency: 1);
        Assert.Equal(1, resumed.SkippedRecipes);
        Assert.Equal(2, resumed.EmbeddedRecipes);
        Assert.Equal(["resume-001", "resume-002", "resume-003"], await db.RecipeEmbeddings
            .OrderBy(embedding => embedding.RecipeId)
            .Select(embedding => embedding.RecipeId)
            .ToListAsync());
    }

    [Fact]
    public void VectorValidation_RejectsZeroNonFiniteAndWrongDimensionVectors()
    {
        Assert.Throws<ArgumentException>(() => EmbeddingVectorValidation.Create([0f, 0f, 0f], 3));
        Assert.Throws<ArgumentException>(() => EmbeddingVectorValidation.Create([1f, float.NaN, 0f], 3));
        Assert.Throws<ArgumentException>(() => EmbeddingVectorValidation.Create([1f, float.PositiveInfinity, 0f], 3));
        Assert.Throws<ArgumentException>(() => EmbeddingVectorValidation.Create([1f, 0f], 3));
    }

    private const string ModelId = "fixture-test:text-embedding-test:dimensions-1536";

    private static RecipeEmbedding Embedding(string recipeId, float[] values, string? modelId = null)
    {
        var padded = new float[RecipeEmbedding.Dimensions];
        Array.Copy(values, padded, values.Length);
        return new RecipeEmbedding
        {
            RecipeId = recipeId,
            Embedding = EmbeddingVectorValidation.Create(padded, RecipeEmbedding.Dimensions),
            ModelId = modelId ?? ModelId,
            InputHash = new string('a', 64)
        };
    }

    private static Recipe CreateRecipe(string id, string name, params string[] ingredients) => new()
    {
        Id = id,
        Name = name,
        Ingredients = ingredients,
        IngredientsRaw = string.Join('\n', ingredients)
    };

    private static double IndependentCosineDistance(float[] left, float[] right)
    {
        var dot = left.Zip(right, (first, second) => (double)first * second).Sum();
        var leftNorm = Math.Sqrt(left.Sum(value => (double)value * value));
        var rightNorm = Math.Sqrt(right.Sum(value => (double)value * value));
        return 1d - dot / (leftNorm * rightNorm);
    }

    private sealed class FakeEmbeddingGenerator(
        string modelId,
        float[] vector,
        int transientFailures = 0,
        int permanentFailureCall = -1) : IRecipeEmbeddingGenerator
    {
        private int _calls;
        private int _remainingFailures = transientFailures;

        public string ModelId { get; } = modelId;
        public int Dimensions => RecipeEmbedding.Dimensions;
        public int Calls => Volatile.Read(ref _calls);

        public Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var call = Interlocked.Increment(ref _calls);
            if (call == permanentFailureCall)
            {
                return Task.FromException<float[]>(new InvalidOperationException("Deterministic provider failure."));
            }

            if (Interlocked.Decrement(ref _remainingFailures) >= 0)
            {
                return Task.FromException<float[]>(
                    new TransientEmbeddingException("Deterministic transient test failure.", new IOException()));
            }

            var padded = new float[Dimensions];
            Array.Copy(vector, padded, vector.Length);
            return Task.FromResult(padded);
        }
    }

    private sealed class SlowEmbeddingGenerator : IRecipeEmbeddingGenerator
    {
        private int _calls;

        public string ModelId => "fixture-test:slow-generator:dimensions-1536";
        public int Dimensions => RecipeEmbedding.Dimensions;
        public int Calls => Volatile.Read(ref _calls);

        public async Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            return Enumerable.Repeat(1f, Dimensions).ToArray();
        }
    }

    private sealed class PostgresFixture : IAsyncDisposable
    {
        private readonly string _schema;
        private readonly NpgsqlDataSource _dataSource;
        private readonly NpgsqlDataSource _admin;

        private PostgresFixture(string schema, NpgsqlDataSource dataSource, NpgsqlDataSource admin)
        {
            _schema = schema;
            _dataSource = dataSource;
            _admin = admin;
        }

        public static async Task<PostgresFixture> CreateAsync()
        {
            var connectionString = Environment.GetEnvironmentVariable("RECIPE_TEST_POSTGRES")
                ?? throw new InvalidOperationException("RECIPE_TEST_POSTGRES is required for pgvector integration tests.");
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            if (builder.Host != "127.0.0.1" || builder.Database != "recipe_search_test")
            {
                throw new InvalidOperationException(
                    "The pgvector integration tests require the disposable loopback recipe_search_test database.");
            }

            var admin = NpgsqlDataSource.Create(builder.ConnectionString);
            await using (var enableExtension = admin.CreateCommand("CREATE EXTENSION IF NOT EXISTS vector"))
            {
                await enableExtension.ExecuteNonQueryAsync();
            }

            var schema = $"recipe_vector_test_{Guid.NewGuid():N}";
            await using (var createSchema = admin.CreateCommand($"CREATE SCHEMA \"{schema}\""))
            {
                await createSchema.ExecuteNonQueryAsync();
            }

            builder.SearchPath = $"{schema},public";
            builder.MaxPoolSize = 8;
            var dataSourceBuilder = new NpgsqlDataSourceBuilder(builder.ConnectionString);
            dataSourceBuilder.UseVector();
            var dataSource = dataSourceBuilder.Build();
            var fixture = new PostgresFixture(schema, dataSource, admin);
            try
            {
                await using var db = fixture.CreateDbContext();
                await db.Database.MigrateAsync();
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public RecipeDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<RecipeDbContext>()
                .UseNpgsql(_dataSource, postgres => postgres.UseVector())
                .Options;
            return new RecipeDbContext(options);
        }

        public async Task<bool> ExtensionExistsAsync()
        {
            await using var command = _admin.CreateCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'vector')");
            return (bool)(await command.ExecuteScalarAsync())!;
        }

        public async Task<bool> TableExistsAsync(string tableName)
        {
            await using var command = _dataSource.CreateCommand(
                "SELECT to_regclass(@name) IS NOT NULL");
            command.Parameters.AddWithValue("name", $"\"{_schema}\".\"{tableName}\"");
            return (bool)(await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            await _dataSource.DisposeAsync();
            await using var dropSchema = _admin.CreateCommand($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE");
            await dropSchema.ExecuteNonQueryAsync();
            await _admin.DisposeAsync();
        }
    }
}
