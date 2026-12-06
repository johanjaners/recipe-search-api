using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RecipeSearch.Api.Data;
using RecipeSearch.Application.Services;
using RecipeSearch.Domain.Models;

namespace RecipeSearch.Baseline;

internal static class BaselineRunner
{
    public static async Task RunAsync(string connectionString)
    {
        const int warmups = 10;
        const int samples = 100;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<RecipeDbContext>().UseNpgsql(connection).Options;
        await using var db = new RecipeDbContext(options);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TEMPORARY TABLE "Recipes" (
                "Id" text PRIMARY KEY, "Name" text NOT NULL, "IngredientsRaw" text NOT NULL,
                "Ingredients" jsonb NOT NULL, "Url" text, "CookTime" text, "PrepTime" text,
                "Source" text, "RecipeYield" text
            )
            """);
        db.Recipes.AddRange(BaselineFixture.Recipes);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "Recipes" """);

        var repository = new EfRecipeRepository(db);
        var ranker = new RecipeRankingService();
        var reports = new List<object>();
        foreach (var item in BaselineFixture.Cases)
        {
            var retrieval = new List<double>();
            var scoring = new List<double>();
            var combined = new List<double>();
            IReadOnlyList<RankedRecipeResult> results = [];
            var candidateCount = 0;
            for (var iteration = -warmups; iteration < samples; iteration++)
            {
                var start = Stopwatch.GetTimestamp();
                var candidates = await repository.GetAllAsync();
                var retrieved = Stopwatch.GetTimestamp();
                results = ranker.Rank(candidates, item.Query, BaselineFixture.Top);
                var ranked = Stopwatch.GetTimestamp();
                candidateCount = candidates.Count;
                if (iteration >= 0)
                {
                    retrieval.Add(Stopwatch.GetElapsedTime(start, retrieved).TotalMilliseconds);
                    scoring.Add(Stopwatch.GetElapsedTime(retrieved, ranked).TotalMilliseconds);
                    combined.Add(Stopwatch.GetElapsedTime(start, ranked).TotalMilliseconds);
                }
            }

            var ids = results.Select(result => result.Recipe.Id).ToArray();
            if (!ids.SequenceEqual(item.ExpectedBaselineIds) || candidateCount != BaselineFixture.Recipes.Count)
            {
                throw new InvalidOperationException($"Baseline mismatch for {item.Label}: candidates={candidateCount}, ids={string.Join(",", ids)}");
            }
            var excludedIds = item.ExcludedIngredient is null ? [] : results
                .Where(result => result.Recipe.Ingredients.Any(ingredient =>
                    ingredient.Contains(item.ExcludedIngredient, StringComparison.OrdinalIgnoreCase)))
                .Select(result => result.Recipe.Id).ToArray();
            reports.Add(new
            {
                item.Label, item.Input, inputCharacters = item.Input.Length, interpretedQuery = item.Query, item.RelevantIds,
                topIds = ids, candidateCount, item.ExcludedIngredient, excludedIds,
                recallAt10 = (double)item.RelevantIds.Count(ids.Contains) / item.RelevantIds.Length,
                exclusionSatisfied = item.ExcludedIngredient is null ? (bool?)null : excludedIds.Length == 0,
                retrievalMs = Percentiles(retrieval), scoringMs = Percentiles(scoring), combinedMs = Percentiles(combined)
            });
        }

        var sql = db.Recipes.AsNoTracking().OrderBy(recipe => recipe.Id).ToQueryString();
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS) " + sql, connection);
        await using var reader = await explain.ExecuteReaderAsync();
        var plan = new List<string>();
        while (await reader.ReadAsync()) plan.Add(reader.GetString(0));

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processorCount = Environment.ProcessorCount,
            postgresVersion = connection.PostgreSqlVersion.ToString(),
            corpusSize = BaselineFixture.Recipes.Count,
            top = BaselineFixture.Top,
            warmupsPerQuery = warmups,
            samplesPerQuery = samples,
            modelLatency = "not measured; fixed preinterpreted queries",
            cases = reports,
            queryPlan = plan
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static object Percentiles(List<double> values)
    {
        values.Sort();
        return new { p50 = values[(int)Math.Ceiling(values.Count * 0.50) - 1], p95 = values[(int)Math.Ceiling(values.Count * 0.95) - 1] };
    }
}
