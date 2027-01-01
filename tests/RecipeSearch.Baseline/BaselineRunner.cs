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
        bool compareSemantic)
    {
        const int warmups = 10;
        const int samples = 100;
        var distractors = compareSemantic ? 8 : 2000;

        if (!compareSemantic && vectorGenerator is LiveEvaluationEmbeddingGenerator)
        {
            throw new InvalidOperationException("Live embeddings require the bounded semantic comparison fixture.");
        }

        var connectionSettings = new NpgsqlConnectionStringBuilder(connectionString);
        if (connectionSettings.Host != "127.0.0.1" ||
            connectionSettings.Database is not ("rs_baseline" or "recipe_search_test"))
        {
            throw new InvalidOperationException("The benchmark requires a disposable loopback baseline database.");
        }

        var corpus = CreateCorpus(distractors);
        ValidateFixture(corpus, compareSemantic);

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
                "Id" text COLLATE "C" PRIMARY KEY, "Name" text NOT NULL, "IngredientsRaw" text NOT NULL,
                "Ingredients" jsonb NOT NULL, "Url" text, "CookTime" text, "PrepTime" text,
                "Source" text, "RecipeYield" text
            )
            """);
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TEMPORARY TABLE "RecipeEmbeddings" (
                "RecipeId" text COLLATE "C" PRIMARY KEY, "Embedding" vector({RecipeEmbedding.Dimensions}) NOT NULL,
                "ModelId" varchar(200) NOT NULL, "InputHash" varchar(64) NOT NULL
            )
            """);
        db.Recipes.AddRange(corpus);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "Recipes" """);

        var (queryVectors, backfill, backfillMs) = await PrepareVectorsAsync(db, vectorGenerator, corpus);

        var repository = new EfRecipeRepository(db);
        var candidateRepository = new CandidateRecipeRepository(db);
        var ranker = new RecipeRankingService();
        var vectorSearch = new RecipeVectorSearch(db, vectorGenerator);

        await db.Database.ExecuteSqlRawAsync("""ANALYZE "RecipeEmbeddings" """);
        var reports = new List<object>();
        foreach (var item in BaselineFixture.Cases)
        {
            var full = new Measurements();
            var filtered = new Measurements();
            var vectorMeasurements = new VectorMeasurements();
            var hybrid = new HybridMeasurements();
            var (vectorQuery, queryEmbeddingMs) = queryVectors[item.Label];
            var paths = new Func<bool, Task>[]
            {
                record => MeasureAsync(() => repository.GetAllAsync(), full, record),
                MeasureVectorAsync,
                MeasureHybridAsync,
                record => MeasureAsync(() => candidateRepository.GetCandidatesAsync(item.Query), filtered, record)
            };
            for (var iteration = -warmups; iteration < samples; iteration++)
            {
                var record = iteration >= 0;
                if (compareSemantic)
                {
                    for (var path = 0; path < paths.Length; path++)
                    {
                        await paths[(path + iteration + warmups) % paths.Length](record);
                    }
                }
                else
                {
                    var (first, second) = iteration % 2 == 0 ? (0, 3) : (3, 0);
                    await paths[first](record);
                    await paths[second](record);
                    await MeasureVectorAsync(record);
                }
            }

            var ids = full.Results.Select(result => result.Recipe.Id).ToArray();
            if (!ids.SequenceEqual(item.ExpectedBaselineIds) ||
                full.CandidateCount != corpus.Length ||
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

            var excludedIds = ExcludedIds(item, full.Results.Select(result => result.Recipe));
            var missedIds = item.RelevantIds.Where(id => !ids.Contains(id)).ToArray();
            var vectorIds = vectorMeasurements.Results.Select(result => result.Recipe.Id).ToArray();
            var vectorMissedIds = item.RelevantIds.Where(id => !vectorIds.Contains(id)).ToArray();
            var vectorExcludedIds = ExcludedIds(item, vectorMeasurements.Results.Select(result => result.Recipe));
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
                    retrievalMs = Percentiles(vectorMeasurements.Retrieval),
                    queryEmbeddingMs = vectorGenerator is LiveEvaluationEmbeddingGenerator ? queryEmbeddingMs : (double?)null
                },
                hybrid = compareSemantic ? hybrid.Report(item) : null,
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
                var candidates = await FindVectorCandidatesAsync();
                var retrieved = Stopwatch.GetTimestamp();
                vectorMeasurements.CandidateCount = backfill.EmbeddedRecipes;
                vectorMeasurements.Results = candidates;
                if (record)
                {
                    vectorMeasurements.Retrieval.Add(Stopwatch.GetElapsedTime(start, retrieved).TotalMilliseconds);
                }
            }

            async Task MeasureHybridAsync(bool record)
            {
                var start = Stopwatch.GetTimestamp();
                var lexical = ranker.Rank(await repository.GetAllAsync(), item.Query, BaselineFixture.Top);
                var vector = await FindVectorCandidatesAsync();
                var retrieved = Stopwatch.GetTimestamp();
                hybrid.Results = ReciprocalRankFusion.Fuse(
                    lexical.Select(result => result.Recipe), vector.Select(result => result.Recipe), BaselineFixture.Top);
                var fused = Stopwatch.GetTimestamp();
                hybrid.CandidateCount = lexical.Select(result => result.Recipe.Id)
                    .Union(vector.Select(result => result.Recipe.Id), StringComparer.Ordinal).Count();
                if (record)
                {
                    hybrid.Fusion.Add(Stopwatch.GetElapsedTime(retrieved, fused).TotalMilliseconds);
                    hybrid.Combined.Add(Stopwatch.GetElapsedTime(start, fused).TotalMilliseconds);
                }
            }

            Task<IReadOnlyList<RecipeVectorSearchResult>> FindVectorCandidatesAsync() =>
                vectorSearch.FindCandidatesAsync(vectorQuery, vectorGenerator.ModelId, BaselineFixture.Top);
        }

        var edgeCases = await VerifyEdgeCasesAsync(db, repository, candidateRepository, ranker);
        var live = vectorGenerator as LiveEvaluationEmbeddingGenerator;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processorCount = Environment.ProcessorCount,
            postgresVersion = connection.PostgreSqlVersion.ToString(),
            corpusSize = corpus.Length,
            evaluationCorpus = new
            {
                lexicalCorpusSize = corpus.Length,
                vectorCorpusSize = backfill.EmbeddedRecipes,
                comparison = "same corpus"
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
            modelLatency = live is null ? null : new
            {
                queryEmbeddingMs = Percentiles(queryVectors.Values.Select(query => query.ElapsedMs)),
                backfillElapsedMs = backfillMs,
                live.Attempts,
                submittedInputBytes = live.SubmittedInputBytes,
                inputTokenUpperBound = live.SubmittedInputBytes,
                maximumAttempts = LiveEvaluationEmbeddingGenerator.MaxAttempts,
                maximumInputTokens = LiveEvaluationEmbeddingGenerator.MaxAttempts * LiveEvaluationEmbeddingGenerator.MaxInputBytes
            },
            queryCount = BaselineFixture.Cases.Count,
            cases = reports,
            edgeCasesVerified = edgeCases
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static Recipe[] CreateCorpus(int distractors) =>
        BaselineFixture.Recipes.Concat(Enumerable.Range(0, distractors).Select(i => new Recipe
        {
            Id = $"d{i:D5}",
            Name = $"Vegetable dish {i}",
            IngredientsRaw = "carrot\npotato",
            Ingredients = ["carrot", "potato"]
        })).ToArray();

    private static void ValidateFixture(IReadOnlyList<Recipe> corpus, bool compareSemantic)
    {
        var fixtureIds = corpus.Select(recipe => recipe.Id).ToHashSet(StringComparer.Ordinal);
        if (BaselineFixture.Cases.SelectMany(item => item.RelevantIds).Any(id => !fixtureIds.Contains(id)))
        {
            throw new InvalidOperationException("Every relevant label must be present in both corpora.");
        }

        if (!compareSemantic)
        {
            return;
        }

        if (corpus.Count != LiveEvaluationEmbeddingGenerator.RecipeCount ||
            BaselineFixture.Cases.Count != LiveEvaluationEmbeddingGenerator.QueryCount)
        {
            throw new InvalidOperationException("The semantic comparison fixture does not match the fixed evaluation budget.");
        }

        foreach (var recipe in corpus)
        {
            LiveEvaluationEmbeddingGenerator.ValidateInput(RecipeEmbeddingText.ForRecipe(recipe));
        }

        foreach (var item in BaselineFixture.Cases)
        {
            LiveEvaluationEmbeddingGenerator.ValidateInput(RecipeEmbeddingText.ForQuery(item.Query));
        }
    }

    private static async Task<(
        Dictionary<string, (float[] Vector, double ElapsedMs)> Queries,
        EmbeddingBackfillResult Backfill,
        double BackfillMs)> PrepareVectorsAsync(
            RecipeDbContext db, IRecipeEmbeddingGenerator generator, IReadOnlyList<Recipe> corpus)
    {
        var live = generator as LiveEvaluationEmbeddingGenerator;
        var maxInputs = live is not null ? LiveEvaluationEmbeddingGenerator.MaxRecipeAttempts : RecipeEmbeddingBackfill.MaximumInputsPerRun;
        using var deadline = new CancellationTokenSource();
        if (live is not null)
        {
            deadline.CancelAfter(LiveEvaluationEmbeddingGenerator.PhaseDeadline);
        }

        try
        {
            var queries = new Dictionary<string, (float[], double)>(StringComparer.Ordinal);
            foreach (var item in BaselineFixture.Cases)
            {
                var start = Stopwatch.GetTimestamp();
                var vector = await generator.GenerateAsync(RecipeEmbeddingText.ForQuery(item.Query), deadline.Token);
                var elapsedMs = live?.LastRequestElapsedMs ?? Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                _ = EmbeddingVectorValidation.Create(vector, RecipeEmbeddingBackfill.Dimensions);
                queries.Add(item.Label, (vector, elapsedMs));
            }

            var backfillStart = Stopwatch.GetTimestamp();
            var backfill = await new RecipeEmbeddingBackfill(db, generator)
                .RunAsync(corpus, maxInputs, batchSize: 32, maxConcurrency: live is not null ? 1 : 4, cancellationToken: deadline.Token);
            if (backfill.EmbeddedRecipes != corpus.Count || backfill.ProviderInputs > maxInputs)
            {
                throw new InvalidOperationException("The bounded backfill must embed exactly the lexical comparison corpus.");
            }

            return (queries, backfill, Stopwatch.GetElapsedTime(backfillStart).TotalMilliseconds);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The live embedding phase exceeded its three-minute deadline.", ex);
        }
    }

    private static string[] ExcludedIds(BaselineCase item, IEnumerable<Recipe> recipes) =>
        item.ExcludedIngredient is null ? [] : recipes
            .Where(recipe => recipe.Ingredients.Any(ingredient =>
                ingredient.Contains(item.ExcludedIngredient, StringComparison.OrdinalIgnoreCase)))
            .Select(recipe => recipe.Id).ToArray();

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

    private static object Percentiles(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        return new
        {
            p50 = ordered[(int)Math.Ceiling(ordered.Length * 0.50) - 1],
            p95 = ordered[(int)Math.Ceiling(ordered.Length * 0.95) - 1]
        };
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

    }

    private sealed class VectorMeasurements
    {
        public List<double> Retrieval { get; } = [];
        public int CandidateCount { get; set; }
        public IReadOnlyList<RecipeVectorSearchResult> Results { get; set; } = [];
    }

    private sealed class HybridMeasurements
    {
        public List<double> Fusion { get; } = [];
        public List<double> Combined { get; } = [];
        public int CandidateCount { get; set; }
        public IReadOnlyList<FusedRecipeResult> Results { get; set; } = [];

        public object Report(BaselineCase item)
        {
            var ids = Results.Select(result => result.Recipe.Id).ToArray();
            var missedIds = item.RelevantIds.Except(ids, StringComparer.Ordinal).ToArray();
            var excludedIds = ExcludedIds(item, Results.Select(result => result.Recipe));
            return new
            {
                candidateCount = CandidateCount,
                topResults = Results.Select(result => new { result.Recipe.Id, result.Score }),
                missedIds,
                nonRelevantTopIds = ids.Except(item.RelevantIds, StringComparer.Ordinal).ToArray(),
                item.ExcludedIngredient,
                excludedIds,
                recallAt5 = (double)(item.RelevantIds.Length - missedIds.Length) / item.RelevantIds.Length,
                exclusionSatisfied = item.ExcludedIngredient is null ? (bool?)null : excludedIds.Length == 0,
                fusionMs = Percentiles(Fusion),
                combinedMs = Percentiles(Combined)
            };
        }
    }
}
