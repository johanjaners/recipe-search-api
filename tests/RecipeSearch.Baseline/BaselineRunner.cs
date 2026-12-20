using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using RecipeSearch.Api.Data;
using RecipeSearch.Application.Services;
using RecipeSearch.Domain.Models;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Baseline;

internal static class BaselineRunner
{
    public static async Task RunAsync(
        string connectionString,
        IRecipeEmbeddingGenerator vectorGenerator,
        int maxInputs,
        int recipeCount)
    {
        const int warmups = 10;
        const int samples = 100;
        const int distractors = 2000;

        var connectionSettings = new NpgsqlConnectionStringBuilder(connectionString);
        if (connectionSettings.Host != "127.0.0.1" ||
            connectionSettings.Database is not ("rs_baseline" or "recipe_search_test"))
        {
            throw new InvalidOperationException("The benchmark requires a disposable loopback baseline database.");
        }

        if (recipeCount < BaselineFixture.Recipes.Count || recipeCount > maxInputs ||
            maxInputs > RecipeEmbeddingBackfill.MaximumInputsPerRun)
        {
            throw new ArgumentOutOfRangeException(nameof(recipeCount), "The vector corpus must contain every labeled recipe and fit the input budget.");
        }

        var fixtureIds = BaselineFixture.Recipes.Select(recipe => recipe.Id).ToHashSet(StringComparer.Ordinal);
        if (BaselineFixture.Cases.SelectMany(item => item.RelevantIds).Any(id => !fixtureIds.Contains(id)))
        {
            throw new InvalidOperationException("Every relevant label must be present in the vector fixture.");
        }

        await using (var extensionConnection = new NpgsqlConnection(connectionString))
        {
            await extensionConnection.OpenAsync();
            await using var checkExtension = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'vector')", extensionConnection);
            if (await checkExtension.ExecuteScalarAsync() is not true)
            {
                throw new InvalidOperationException("The disposable database must have the vector extension preinstalled.");
            }
        }

        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
        dataSourceBuilder.UseVector();
        await using var dataSource = dataSourceBuilder.Build();
        await using var connection = await dataSource.OpenConnectionAsync();

        var options = new DbContextOptionsBuilder<RecipeDbContext>()
            .UseNpgsql(connection, postgres => postgres.UseVector())
            .Options;
        await using var db = new RecipeDbContext(options);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TEMPORARY TABLE "Recipes" (
                "Id" text PRIMARY KEY, "Name" text NOT NULL, "IngredientsRaw" text NOT NULL,
                "Ingredients" jsonb NOT NULL, "Url" text, "CookTime" text, "PrepTime" text,
                "Source" text, "RecipeYield" text
            )
            """);
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TEMPORARY TABLE "RecipeEmbeddings" (
                "RecipeId" text PRIMARY KEY, "Embedding" vector({RecipeEmbedding.Dimensions}) NOT NULL,
                "ModelId" varchar(200) NOT NULL, "InputHash" varchar(64) NOT NULL
            )
            """);
        var corpus = BaselineFixture.Recipes.Concat(Enumerable.Range(0, distractors).Select(i => new Recipe
        {
            Id = $"d{i:D5}",
            Name = $"Vegetable dish {i}",
            IngredientsRaw = "carrot\npotato",
            Ingredients = ["carrot", "potato"]
        })).ToArray();
        db.Recipes.AddRange(corpus);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "Recipes" """);

        var queryVectors = new Dictionary<string, float[]>(StringComparer.Ordinal);
        foreach (var item in BaselineFixture.Cases)
        {
            var vector = await vectorGenerator.GenerateAsync(RecipeEmbeddingText.ForQuery(item.Query));
            _ = EmbeddingVectorValidation.Create(vector, RecipeEmbeddingBackfill.Dimensions);
            queryVectors.Add(item.Label, vector);
        }

        var repository = new EfRecipeRepository(db);
        var candidateRepository = new CandidateRecipeRepository(db);
        var ranker = new RecipeRankingService();
        var vectorSearch = new RecipeVectorSearch(db, vectorGenerator);
        var backfill = await new RecipeEmbeddingBackfill(db, vectorGenerator)
            .RunAsync(
                corpus.Take(recipeCount).ToArray(),
                maxInputs,
                batchSize: 32,
                maxConcurrency: 4);
        var targetCount = Math.Min(recipeCount, corpus.Length);
        if (backfill.EmbeddedRecipes != targetCount || backfill.ProviderInputs > maxInputs)
        {
            throw new InvalidOperationException("The vector fixture backfill exceeded its requested input limit.");
        }

        await db.Database.ExecuteSqlRawAsync("""ANALYZE "RecipeEmbeddings" """);
        var reports = new List<object>();
        foreach (var item in BaselineFixture.Cases)
        {
            var full = new Measurements();
            var filtered = new Measurements();
            var vectorMeasurements = new VectorMeasurements();
            var vectorQuery = queryVectors[item.Label];
            for (var iteration = -warmups; iteration < samples; iteration++)
            {
                // Alternate order to avoid consistently favoring either path.
                if (iteration % 2 == 0)
                {
                    await MeasureAsync(() => repository.GetAllAsync(), full, iteration >= 0);
                    await MeasureAsync(() => candidateRepository.GetCandidatesAsync(item.Query), filtered, iteration >= 0);
                    await MeasureVectorAsync(iteration >= 0);
                }
                else
                {
                    await MeasureAsync(() => candidateRepository.GetCandidatesAsync(item.Query), filtered, iteration >= 0);
                    await MeasureAsync(() => repository.GetAllAsync(), full, iteration >= 0);
                    await MeasureVectorAsync(iteration >= 0);
                }
            }

            var ids = full.Results.Select(result => result.Recipe.Id).ToArray();
            if (!ids.SequenceEqual(item.ExpectedBaselineIds) ||
                full.CandidateCount != BaselineFixture.Recipes.Count + distractors ||
                !SameResults(full.Results, filtered.Results))
            {
                throw new InvalidOperationException($"Comparison mismatch for {item.Label}.");
            }
            if (item.Label == "exact" && filtered.CandidateCount >= full.CandidateCount)
            {
                throw new InvalidOperationException("The selective case did not reduce candidate transfers.");
            }
            var allResults = ranker.Rank(await repository.GetAllAsync(), item.Query, int.MaxValue);
            var candidateResults = ranker.Rank(await candidateRepository.GetCandidatesAsync(item.Query), item.Query, int.MaxValue);
            if (!SameResults(allResults, candidateResults))
            {
                throw new InvalidOperationException($"Full result comparison mismatch for {item.Label}.");
            }

            var excludedIds = item.ExcludedIngredient is null ? [] : full.Results
                .Where(result => result.Recipe.Ingredients.Any(ingredient =>
                    ingredient.Contains(item.ExcludedIngredient, StringComparison.OrdinalIgnoreCase)))
                .Select(result => result.Recipe.Id).ToArray();
            var missedIds = item.RelevantIds.Where(id => !ids.Contains(id)).ToArray();
            var vectorIds = vectorMeasurements.Results.Select(result => result.Recipe.Id).ToArray();
            var vectorMissedIds = item.RelevantIds.Where(id => !vectorIds.Contains(id)).ToArray();
            var vectorExcludedIds = item.ExcludedIngredient is null ? [] : vectorMeasurements.Results
                .Where(result => result.Recipe.Ingredients.Any(ingredient =>
                    ingredient.Contains(item.ExcludedIngredient, StringComparison.OrdinalIgnoreCase)))
                .Select(result => result.Recipe.Id).ToArray();
            reports.Add(new
            {
                item.Label, item.Category, item.Input, inputCharacters = item.Input.Length, interpretedQuery = item.Query, item.RelevantIds,
                topResults = full.Results.Select(result => new { result.Recipe.Id, result.Score }),
                missedIds,
                nonRelevantTopIds = ids.Where(id => !item.RelevantIds.Contains(id)).ToArray(),
                item.ExcludedIngredient, excludedIds,
                recallAt5 = (double)(item.RelevantIds.Length - missedIds.Length) / item.RelevantIds.Length,
                exclusionSatisfied = item.ExcludedIngredient is null ? (bool?)null : excludedIds.Length == 0,
                full = full.Report(), filtered = filtered.Report(),
                vector = new
                {
                    candidateCount = vectorMeasurements.CandidateCount,
                    topResults = vectorMeasurements.Results.Select(result => new
                    {
                        result.Recipe.Id,
                        distance = result.Distance
                    }),
                    missedIds = vectorMissedIds,
                    nonRelevantTopIds = vectorIds.Where(id => !item.RelevantIds.Contains(id)).ToArray(),
                    item.ExcludedIngredient,
                    excludedIds = vectorExcludedIds,
                    recallAt5 = (double)(item.RelevantIds.Length - vectorMissedIds.Length) / item.RelevantIds.Length,
                    exclusionSatisfied = item.ExcludedIngredient is null ? (bool?)null : vectorExcludedIds.Length == 0,
                    retrievalMs = vectorMeasurements.Report()
                },
                fullPlan = await ExplainAsync(db.Recipes.AsNoTracking().OrderBy(recipe => recipe.Id)),
                filteredPlan = await ExplainAsync(candidateRepository.CandidateQuery(item.Query))
            });

            async Task MeasureAsync(Func<Task<IReadOnlyList<Recipe>>> retrieve, Measurements measurement, bool record)
            {
                var start = Stopwatch.GetTimestamp();
                var candidates = await retrieve();
                var retrieved = Stopwatch.GetTimestamp();
                var results = ranker.Rank(candidates, item.Query, BaselineFixture.Top);
                var ranked = Stopwatch.GetTimestamp();
                measurement.CandidateCount = candidates.Count;
                measurement.Results = results;
                if (record)
                {
                    measurement.Retrieval.Add(Stopwatch.GetElapsedTime(start, retrieved).TotalMilliseconds);
                    measurement.Scoring.Add(Stopwatch.GetElapsedTime(retrieved, ranked).TotalMilliseconds);
                    measurement.Combined.Add(Stopwatch.GetElapsedTime(start, ranked).TotalMilliseconds);
                }
            }

            async Task MeasureVectorAsync(bool record)
            {
                var start = Stopwatch.GetTimestamp();
                var candidates = await vectorSearch.FindCandidatesAsync(
                    vectorQuery,
                    vectorGenerator.ModelId,
                    BaselineFixture.Top);
                var retrieved = Stopwatch.GetTimestamp();
                vectorMeasurements.CandidateCount = backfill.EmbeddedRecipes;
                vectorMeasurements.Results = candidates;
                if (record)
                {
                    vectorMeasurements.Retrieval.Add(Stopwatch.GetElapsedTime(start, retrieved).TotalMilliseconds);
                }
            }
        }

        var edgeCases = await VerifyEdgeCasesAsync(db, repository, candidateRepository, ranker);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processorCount = Environment.ProcessorCount,
            postgresVersion = connection.PostgreSqlVersion.ToString(),
            corpusSize = BaselineFixture.Recipes.Count + distractors,
            evaluationCorpus = new
            {
                lexicalCorpusSize = corpus.Length,
                vectorCorpusSize = backfill.EmbeddedRecipes,
                comparison = backfill.EmbeddedRecipes == corpus.Length
                    ? "same corpus"
                    : "cross-corpus; relevance and latency are not directly comparable"
            },
            top = BaselineFixture.Top,
            warmupsPerQuery = warmups,
            samplesPerQuery = samples,
            vectorFixture = new
            {
                generator = vectorGenerator.ModelId,
                backfill,
                note = vectorGenerator is SyntheticHashEmbeddingGenerator
                    ? "Synthetic hashing vectors validate exact pgvector plumbing; they are not Azure OpenAI embeddings."
                    : "Live Azure embeddings; model latency is excluded from retrieval timings."
            },
            modelLatency = "not measured; fixed preinterpreted queries",
            queryCount = BaselineFixture.Cases.Count,
            cases = reports,
            edgeCasesVerified = edgeCases
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task<int> VerifyEdgeCasesAsync(
        RecipeDbContext db,
        EfRecipeRepository repository,
        CandidateRecipeRepository candidateRepository,
        RecipeRankingService ranker)
    {
        db.Recipes.AddRange(
            new Recipe { Id = "e01", Name = "Plain", IngredientsRaw = "unrelated", Ingredients = ["hidden fish"] },
            new Recipe { Id = "e02", Name = "Coconut milk special", IngredientsRaw = "unrelated", Ingredients = [] },
            new Recipe { Id = "e03", Name = "Plain", IngredientsRaw = "unrelated", Ingredients = ["milk powder"] },
            new Recipe { Id = "e04", Name = "Plain", IngredientsRaw = "raw-only %_\\ sauce", Ingredients = [] },
            new Recipe { Id = "e05", Name = "Café FISH", IngredientsRaw = "unrelated", Ingredients = [] },
            new Recipe { Id = "e06", Name = "Plain", IngredientsRaw = "unrelated", Ingredients = ["lime \"zest\""] },
            new Recipe { Id = "e07", Name = "Plain", IngredientsRaw = "unrelated", Ingredients = ["crème"] },
            new Recipe { Id = "e08", Name = "Plain", IngredientsRaw = "carrot\t", Ingredients = ["carrot"] });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var cases = new (InterpretedQuery Query, string ExpectedId, bool Fallback)[]
        {
            (new() { Ingredients = ["fish"] }, "e01", false),
            (new() { Ingredients = ["coconut milk"] }, "e02", false),
            (new() { Ingredients = ["coconut milk"] }, "e03", false),
            (new() { Ingredients = ["  MiLk  "] }, "e03", false),
            (new() { Keywords = ["%_\\"] }, "e04", false),
            (new() { Keywords = ["FISH"] }, "e05", false),
            (new() { Ingredients = ["\"zest\""] }, "e06", false),
            (new() { Ingredients = ["crème"] }, "e07", true),
            (new() { Ingredients = [" "] }, "e08", true),
            (new() { Keywords = [""] }, "e08", true),
            (new() { Keywords = ["carrot\t"] }, "e08", true),
            (new() { Keywords = ["' OR 1=1 --"] }, "", false)
        };
        var all = await repository.GetAllAsync();
        foreach (var (query, expectedId, fallback) in cases)
        {
            var candidates = await candidateRepository.GetCandidatesAsync(query);
            var expected = ranker.Rank(all, query, int.MaxValue);
            var actual = ranker.Rank(candidates, query, int.MaxValue);
            if (!SameResults(expected, actual) ||
                (expectedId.Length > 0 && !expected.Any(result => result.Recipe.Id == expectedId)) ||
                (fallback && candidates.Count != all.Count))
            {
                throw new InvalidOperationException($"Candidate coverage mismatch for {JsonSerializer.Serialize(query)}.");
            }
        }
        var emptyCandidates = await candidateRepository.GetCandidatesAsync(new InterpretedQuery());
        if (emptyCandidates.Count != all.Count)
        {
            throw new InvalidOperationException("Empty query did not use the full-corpus fallback.");
        }
        var asciiCandidates = await candidateRepository.GetCandidatesAsync(new InterpretedQuery { Ingredients = ["fish"] });
        if (!asciiCandidates.Any(recipe => recipe.Id == "e07"))
        {
            throw new InvalidOperationException("ASCII filtering did not retain the non-ASCII ingredient row.");
        }
        return cases.Length + 2;
    }

    private static bool SameResults(IReadOnlyList<RankedRecipeResult> left, IReadOnlyList<RankedRecipeResult> right) =>
        left.Select(result => (result.Recipe.Id, result.Score))
            .SequenceEqual(right.Select(result => (result.Recipe.Id, result.Score)));

    private static async Task<List<string>> ExplainAsync(IQueryable<Recipe> query)
    {
        await using var command = query.CreateDbCommand();
        command.CommandText = "EXPLAIN (ANALYZE, BUFFERS) " + command.CommandText;
        await using var reader = await command.ExecuteReaderAsync();
        var plan = new List<string>();
        while (await reader.ReadAsync()) plan.Add(reader.GetString(0));
        return plan;
    }

    private sealed class Measurements
    {
        public List<double> Retrieval { get; } = [];
        public List<double> Scoring { get; } = [];
        public List<double> Combined { get; } = [];
        public int CandidateCount { get; set; }
        public IReadOnlyList<RankedRecipeResult> Results { get; set; } = [];

        public object Report() => new
        {
            candidateCount = CandidateCount,
            retrievalMs = Percentiles(Retrieval),
            scoringMs = Percentiles(Scoring),
            combinedMs = Percentiles(Combined)
        };

        private static object Percentiles(List<double> values)
        {
            values.Sort();
            return new
            {
                p50 = values[(int)Math.Ceiling(values.Count * 0.50) - 1],
                p95 = values[(int)Math.Ceiling(values.Count * 0.95) - 1]
            };
        }

    }

    private sealed class VectorMeasurements
    {
        public List<double> Retrieval { get; } = [];
        public int CandidateCount { get; set; }
        public IReadOnlyList<RecipeVectorSearchResult> Results { get; set; } = [];

        public object Report()
        {
            Retrieval.Sort();
            return new
            {
                p50 = Retrieval[(int)Math.Ceiling(Retrieval.Count * 0.50) - 1],
                p95 = Retrieval[(int)Math.Ceiling(Retrieval.Count * 0.95) - 1]
            };
        }
    }
}
