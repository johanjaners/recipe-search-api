using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using RecipeSearch.Api.Data;
using RecipeSearch.Baseline;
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

[Collection("DisposablePostgres")]
public sealed class RecipeVectorSearchTests
{
    [DisposablePgvectorFact]
    public async Task StartupMigrations_StopsBeforeVectorAndDoesNotRollbackAppliedVector()
    {
        await using var fixture = await PostgresFixture.CreateAsync(migrate: false);
        await using var db = fixture.CreateDbContext();
        await StartupMigrations.ApplyAsync(db);
        Assert.False(await fixture.TableExistsAsync("RecipeEmbeddings"));
        Assert.Contains("20261212121859_AddAiAttemptQuota", await db.Database.GetAppliedMigrationsAsync());

        await db.Database.MigrateAsync();
        await StartupMigrations.ApplyAsync(db);
        Assert.True(await fixture.TableExistsAsync("RecipeEmbeddings"));
    }

    [DisposablePgvectorFact]
    public async Task StartupMigrations_ChecksHistoryAfterWaitingForMigrationLock()
    {
        await using var fixture = await PostgresFixture.CreateAsync(migrate: false);
        await using var competingDb = fixture.CreateDbContext();
        var historyRepository = competingDb.GetService<IHistoryRepository>();
        await historyRepository.CreateIfNotExistsAsync();
        await using var transaction = await competingDb.Database.BeginTransactionAsync();
        using var migrationLock = await historyRepository.AcquireDatabaseLockAsync();
        await competingDb.Database.MigrateAsync();

        await using var startupDb = fixture.CreateDbContext();
        var startup = StartupMigrations.ApplyAsync(startupDb);
        await fixture.WaitForHistoryLockWaitAsync(TimeSpan.FromSeconds(10));
        await transaction.CommitAsync();
        await startup.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(await fixture.TableExistsAsync("RecipeEmbeddings"));
    }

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
        Assert.Equal(1, generator.Calls);
    }

    [DisposablePgvectorFact]
    public async Task HybridCandidates_ShareTheDailyQuota_AndFallBackWithoutAnotherProviderCall()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = fixture.CreateDbContext();
        db.Recipes.AddRange(CreateRecipe("a", "Fish curry", "fish"), CreateRecipe("b", "Beef pie", "beef"));
        db.RecipeEmbeddings.AddRange(Embedding("a", [1f, 0f]), Embedding("b", [0f, 1f]));
        await db.SaveChangesAsync();
        var quota = new PostgresAiAttemptQuota(fixture.DataSource, 2);
        Assert.True(await quota.TryAcquireAsync(CancellationToken.None));
        var provider = new FakeEmbeddingGenerator(ModelId, [1f, 0f]);
        var candidates = CreateCandidateSearch(db, new QuotaGuardedEmbeddingGenerator(provider, quota));
        var query = new InterpretedQuery { Ingredients = ["fish"], TranslatedQuery = "fish" };

        Assert.Equal(["a", "b"], (await candidates.FindCandidatesAsync(query, 5)).Select(recipe => recipe.Id));
        Assert.Empty(await candidates.FindCandidatesAsync(query, 5));

        Assert.Equal(1, provider.Calls);
        await using var attempts = fixture.DataSource.CreateCommand("""SELECT "Attempts" FROM "AiAttemptQuotas" WHERE "Id" = 1""");
        Assert.Equal(2, (int)(await attempts.ExecuteScalarAsync())!);
    }

    [DisposablePgvectorFact]
    public async Task HybridCandidates_WithoutTheVectorTable_FallBackBeforeQuotaOrProvider()
    {
        await using var fixture = await PostgresFixture.CreateAsync(migrate: false);
        await using var db = fixture.CreateDbContext();
        await StartupMigrations.ApplyAsync(db);
        var quota = new Mock<IAiAttemptQuota>(MockBehavior.Strict);
        var provider = new FakeEmbeddingGenerator(ModelId, [1f, 0f]);
        var candidates = CreateCandidateSearch(db, new QuotaGuardedEmbeddingGenerator(provider, quota.Object));

        Assert.Empty(await candidates.FindCandidatesAsync(
            new InterpretedQuery { Ingredients = ["fish"], TranslatedQuery = "fish" }, 5));
        Assert.Equal(0, provider.Calls);
    }

    [DisposablePgvectorFact]
    public async Task HybridCandidates_ProviderFailure_FallsBackToLexical()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = await CreateHybridFixtureDbAsync(fixture);
        var provider = new FakeEmbeddingGenerator(ModelId, [1f, 0f], permanentFailureCall: 1);

        Assert.Empty(await CreateCandidateSearch(db, provider).FindCandidatesAsync(FishQuery, 5));
        Assert.Equal(1, provider.Calls);
    }

    [DisposablePgvectorFact]
    public async Task HybridCandidates_DeadlineExpiry_FallsBackToLexical()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = await CreateHybridFixtureDbAsync(fixture);
        var provider = new HangingEmbeddingGenerator(ModelId);
        var elapsed = Stopwatch.StartNew();

        Assert.Empty(await CreateCandidateSearch(db, provider).FindCandidatesAsync(FishQuery, 5));

        Assert.True(provider.Started.Task.IsCompleted);
        Assert.InRange(elapsed.Elapsed, FallbackRecipeVectorCandidateSearch.Deadline - TimeSpan.FromMilliseconds(100),
            FallbackRecipeVectorCandidateSearch.Deadline + TimeSpan.FromSeconds(5));
    }

    [DisposablePgvectorFact]
    public async Task HybridCandidates_CallerCancellation_Propagates()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = await CreateHybridFixtureDbAsync(fixture);
        var provider = new HangingEmbeddingGenerator(ModelId);
        using var caller = new CancellationTokenSource();

        var search = CreateCandidateSearch(db, provider).FindCandidatesAsync(FishQuery, 5, caller.Token);
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
    }

    private static readonly InterpretedQuery FishQuery = new() { Ingredients = ["fish"], TranslatedQuery = "fish" };

    private static async Task<RecipeDbContext> CreateHybridFixtureDbAsync(PostgresFixture fixture)
    {
        var db = fixture.CreateDbContext();
        db.Recipes.AddRange(CreateRecipe("a", "Fish curry", "fish"), CreateRecipe("b", "Beef pie", "beef"));
        db.RecipeEmbeddings.AddRange(Embedding("a", [1f, 0f]), Embedding("b", [0f, 1f]));
        await db.SaveChangesAsync();
        return db;
    }

    private static FallbackRecipeVectorCandidateSearch CreateCandidateSearch(
        RecipeDbContext db, IRecipeEmbeddingGenerator generator) =>
        new(db, new RecipeVectorSearch(db, generator), generator,
            NullLogger<FallbackRecipeVectorCandidateSearch>.Instance);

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

        db.ChangeTracker.Clear();
        var updated = CreateRecipe("002", "Grilled salmon", "salmon", "lemon");
        db.Recipes.Attach(updated);
        db.Entry(updated).Property(recipe => recipe.Name).IsModified = true;
        db.Entry(updated).Property(recipe => recipe.Ingredients).IsModified = true;
        db.Entry(updated).Property(recipe => recipe.IngredientsRaw).IsModified = true;
        await db.SaveChangesAsync();
        var staleInput = CreateRecipe("002", "Grilled fish", "fish", "lemon");
        var changedRun = await backfill.RunAsync([staleInput], maxInputs: 1, maxConcurrency: 1);
        Assert.Equal(1, changedRun.EmbeddedRecipes);
        Assert.Equal(5, generator.Calls);
        Assert.Equal(RecipeEmbeddingText.ForRecipe(updated), generator.Inputs.Last());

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
        using var cancellation = new CancellationTokenSource();
        var task = backfill.RunAsync(
            recipes,
            maxInputs: 4,
            batchSize: 2,
            maxConcurrency: 1,
            cancellationToken: cancellation.Token);
        await generator.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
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

    [DisposablePgvectorFact]
    public async Task Backfill_CommitFailureCanBeRetriedWithSameContext()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = fixture.CreateDbContext();
        var recipe = CreateRecipe("commit-001", "Fish curry", "fish");
        db.Recipes.Add(recipe);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION reject_embedding_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'test commit failure'; END $$;
            CREATE CONSTRAINT TRIGGER reject_embedding_commit
            AFTER INSERT OR UPDATE ON "RecipeEmbeddings"
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION reject_embedding_commit();
            """);

        var backfill = new RecipeEmbeddingBackfill(db, new FakeEmbeddingGenerator(ModelId, [1f, 2f]));
        await Assert.ThrowsAsync<PostgresException>(() => backfill.RunAsync([recipe], maxInputs: 2));
        Assert.Empty(await db.RecipeEmbeddings.AsNoTracking().ToListAsync());
        await db.Database.ExecuteSqlRawAsync("""DROP TRIGGER reject_embedding_commit ON "RecipeEmbeddings" """);
        var retry = await backfill.RunAsync([recipe], maxInputs: 2);
        Assert.Equal(1, retry.EmbeddedRecipes);
        Assert.Single(await db.RecipeEmbeddings.AsNoTracking().ToListAsync());

        await db.Database.ExecuteSqlRawAsync("""
            CREATE CONSTRAINT TRIGGER reject_embedding_commit
            AFTER INSERT OR UPDATE ON "RecipeEmbeddings"
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION reject_embedding_commit();
            """);
        var updated = CreateRecipe("commit-001", "Updated fish curry", "fish");
        db.ChangeTracker.Clear();
        db.Recipes.Attach(updated);
        db.Entry(updated).Property(item => item.Name).IsModified = true;
        db.Entry(updated).Property(item => item.Ingredients).IsModified = true;
        db.Entry(updated).Property(item => item.IngredientsRaw).IsModified = true;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<PostgresException>(() => backfill.RunAsync([updated], maxInputs: 2));
        await db.Database.ExecuteSqlRawAsync("""DROP TRIGGER reject_embedding_commit ON "RecipeEmbeddings" """);
        var updateRetry = await backfill.RunAsync([updated], maxInputs: 2);
        Assert.Equal(1, updateRetry.EmbeddedRecipes);
    }

    [DisposablePgvectorFact]
    public async Task Backfill_RejectsRecipeChangesDuringEmbeddingGeneration()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = fixture.CreateDbContext();
        var recipe = CreateRecipe("race-001", "Grilled fish", "fish", "lemon");
        db.Recipes.Add(recipe);
        await db.SaveChangesAsync();
        var generator = new BlockingEmbeddingGenerator();
        var backfill = new RecipeEmbeddingBackfill(db, generator);
        var task = backfill.RunAsync([recipe], maxInputs: 2);
        await generator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using var updateDb = fixture.CreateDbContext();
        var updated = CreateRecipe(recipe.Id, "Grilled salmon", "salmon", "lemon");
        updateDb.Recipes.Attach(updated);
        updateDb.Entry(updated).Property(item => item.Name).IsModified = true;
        updateDb.Entry(updated).Property(item => item.Ingredients).IsModified = true;
        updateDb.Entry(updated).Property(item => item.IngredientsRaw).IsModified = true;
        await updateDb.SaveChangesAsync();
        generator.Release.TrySetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => task);
        Assert.Empty(await db.RecipeEmbeddings.AsNoTracking().ToListAsync());
    }

    [Fact]
    public void QueryEmbeddingText_DoesNotDuplicateDetailsWithoutTranslation()
    {
        var text = RecipeEmbeddingText.ForQuery(new InterpretedQuery
        {
            Ingredients = ["fish"],
            Keywords = ["curry"]
        });

        Assert.Equal("fish\ncurry", text);
    }

    [DisposablePgvectorFact]
    public async Task Backfill_RetriesProviderTimeoutWithinBudget()
    {
        await using var fixture = await PostgresFixture.CreateAsync();
        await using var db = fixture.CreateDbContext();
        var recipe = CreateRecipe("retry-timeout", "Fish curry", "fish");
        db.Recipes.Add(recipe);
        await db.SaveChangesAsync();
        var generator = new FakeEmbeddingGenerator(ModelId, [1f, 2f], timeoutFailures: 1);
        var result = await new RecipeEmbeddingBackfill(db, generator).RunAsync([recipe], maxInputs: 2);
        Assert.Equal(2, result.ProviderInputs);
        Assert.Equal(2, generator.Calls);
        Assert.Single(await db.RecipeEmbeddings.ToListAsync());

        var secondRecipe = CreateRecipe("retry-budget", "Chicken rice", "chicken");
        db.Recipes.Add(secondRecipe);
        await db.SaveChangesAsync();
        var limitedGenerator = new FakeEmbeddingGenerator(ModelId, [1f, 2f], timeoutFailures: 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new RecipeEmbeddingBackfill(db, limitedGenerator).RunAsync([secondRecipe], maxInputs: 1));
        Assert.Equal(1, limitedGenerator.Calls);
        Assert.False(await db.RecipeEmbeddings.AnyAsync(item => item.RecipeId == secondRecipe.Id));
    }

    [Fact]
    public void AzureEmbeddingGenerator_RejectsUnknownModelsAndDimensionsBeforeCalls()
    {
        Assert.Throws<ArgumentException>(() => new AzureOpenAiEmbeddingGenerator(
            "https://example.openai.azure.com", "test-key", "test-deployment", "unknown:1", 1536));
        Assert.Throws<ArgumentException>(() => new AzureOpenAiEmbeddingGenerator(
            "https://example.openai.azure.com", "test-key", "test-deployment", "text-embedding-3-small:1", 3072));
        Assert.Throws<ArgumentException>(() => new AzureOpenAiEmbeddingGenerator(
            "https://example.openai.azure.com", "test-key", "test-deployment", "text-embedding-3-small", 1536));
        var generator = new AzureOpenAiEmbeddingGenerator(
            "https://example.openai.azure.com", "test-key", "test-deployment", "text-embedding-3-large:1", 1536);
        Assert.Equal(1536, generator.Dimensions);
    }

    [Theory]
    [InlineData("Host=example.com;Database=rs_baseline;Username=test")]
    [InlineData("Host=127.0.0.1;Database=unexpected_database;Username=test")]
    public async Task Benchmark_RejectsUnsafeDatabaseBeforeProviderCalls(string connectionString)
    {
        var generator = new FakeEmbeddingGenerator(ModelId, [1f, 2f]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => BaselineRunner.RunAsync(
            connectionString, generator, compareSemantic: true));
        Assert.Equal(0, generator.Calls);
    }

    [DisposablePgvectorFact]
    public async Task Benchmark_GeneratesQueryVectorsBeforeRecipeBackfill()
    {
        var generator = new FakeEmbeddingGenerator(ModelId, [1f, 2f], permanentFailureCall: 1);
        var connectionString = Environment.GetEnvironmentVariable("RECIPE_TEST_POSTGRES")
            ?? throw new InvalidOperationException("RECIPE_TEST_POSTGRES is required for pgvector integration tests.");

        await Assert.ThrowsAsync<InvalidOperationException>(() => BaselineRunner.RunAsync(
            connectionString, generator, compareSemantic: true));

        Assert.Equal(1, generator.Calls);
        Assert.Equal(RecipeEmbeddingText.ForQuery(BaselineFixture.Cases[0].Query), generator.Inputs.Single());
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
        int permanentFailureCall = -1,
        int timeoutFailures = 0) : IRecipeEmbeddingGenerator
    {
        private int _calls;
        private int _remainingFailures = transientFailures;
        private int _remainingTimeouts = timeoutFailures;

        public string ModelId { get; } = modelId;
        public int Dimensions => RecipeEmbedding.Dimensions;
        public int Calls => Volatile.Read(ref _calls);
        public ConcurrentQueue<string> Inputs { get; } = new();

        public Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Inputs.Enqueue(text);
            var call = Interlocked.Increment(ref _calls);
            if (call == permanentFailureCall)
            {
                return Task.FromException<float[]>(new InvalidOperationException("Deterministic provider failure."));
            }

            if (Interlocked.Decrement(ref _remainingTimeouts) >= 0)
            {
                return Task.FromException<float[]>(new TimeoutException("Deterministic provider timeout."));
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

    private sealed class BlockingEmbeddingGenerator : IRecipeEmbeddingGenerator
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ModelId => "fixture-test:blocking-generator:dimensions-1536";
        public int Dimensions => RecipeEmbedding.Dimensions;

        public async Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return Enumerable.Repeat(1f, Dimensions).ToArray();
        }
    }

    private sealed class HangingEmbeddingGenerator(string modelId) : IRecipeEmbeddingGenerator
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ModelId { get; } = modelId;
        public int Dimensions => RecipeEmbedding.Dimensions;

        public async Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        }
    }

    private sealed class SlowEmbeddingGenerator : IRecipeEmbeddingGenerator
    {
        private int _calls;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ModelId => "fixture-test:slow-generator:dimensions-1536";
        public int Dimensions => RecipeEmbedding.Dimensions;
        public int Calls => Volatile.Read(ref _calls);

        public async Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Started.TrySetResult();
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

        public static async Task<PostgresFixture> CreateAsync(bool migrate = true)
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
                if (migrate)
                {
                    await using var db = fixture.CreateDbContext();
                    await db.Database.MigrateAsync();
                }
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public NpgsqlDataSource DataSource => _dataSource;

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

        public async Task WaitForHistoryLockWaitAsync(TimeSpan timeout)
        {
            await using var command = _admin.CreateCommand("""
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_locks l
                    JOIN pg_class c ON c.oid = l.relation
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = @schema
                      AND c.relname = '__EFMigrationsHistory'
                      AND NOT l.granted)
                """);
            command.Parameters.AddWithValue("schema", _schema);
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (await command.ExecuteScalarAsync() is true)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25));
            }

            throw new TimeoutException("Startup did not wait for the migration history lock.");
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
