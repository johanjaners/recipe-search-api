using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using RecipeSearch.Domain.Models;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Api.Data;

public sealed class RecipeEmbeddingBackfill(
    RecipeDbContext dbContext,
    IRecipeEmbeddingGenerator generator,
    TimeSpan? requestTimeout = null)
{
    public const int Dimensions = RecipeEmbedding.Dimensions;
    public const int MaximumInputsPerRun = 2016;
    public const int MaximumBatchSize = 64;
    public const int MaximumConcurrency = 4;
    private const int MaximumAttempts = 2;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);
    private readonly TimeSpan _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);

    public async Task<EmbeddingBackfillResult> RunAsync(
        IReadOnlyList<Recipe> recipes,
        int maxInputs = MaximumInputsPerRun,
        int batchSize = 16,
        int maxConcurrency = 2,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recipes);
        if (maxInputs is < 1 or > MaximumInputsPerRun || recipes.Count > maxInputs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxInputs),
                $"The run may submit at most {MaximumInputsPerRun} recipe inputs, including retries.");
        }

        if (batchSize is < 1 or > MaximumBatchSize)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize));
        }

        if (maxConcurrency is < 1 or > MaximumConcurrency)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
        }

        if (_requestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        }

        if (string.IsNullOrWhiteSpace(generator.ModelId) || generator.ModelId.Length > 200)
        {
            throw new InvalidOperationException("The embedding model identity must be between 1 and 200 characters.");
        }

        if (generator.Dimensions != Dimensions)
        {
            throw new InvalidOperationException(
                $"The embedding generator must return exactly {Dimensions} dimensions.");
        }

        if (recipes.Select(recipe => recipe.Id).Distinct(StringComparer.Ordinal).Count() != recipes.Count)
        {
            throw new ArgumentException("The fixture contains duplicate recipe IDs.", nameof(recipes));
        }

        var recipeIds = recipes.Select(recipe => recipe.Id).ToArray();
        var storedRecipes = await dbContext.Recipes
            .AsNoTracking()
            .Where(recipe => recipeIds.Contains(recipe.Id))
            .ToDictionaryAsync(recipe => recipe.Id, cancellationToken);
        if (storedRecipes.Count != recipeIds.Length)
        {
            throw new InvalidOperationException("Every backfill recipe must exist in the database.");
        }

        var existing = await dbContext.RecipeEmbeddings
            .Where(embedding => recipeIds.Contains(embedding.RecipeId))
            .ToDictionaryAsync(embedding => embedding.RecipeId, cancellationToken);

        var pending = recipes
            .OrderBy(recipe => recipe.Id, StringComparer.Ordinal)
            .Select(recipe =>
            {
                var text = RecipeEmbeddingText.ForRecipe(storedRecipes[recipe.Id]);
                return new PendingEmbedding(recipe.Id, text, GetInputHash(text));
            })
            .Where(item =>
                !existing.TryGetValue(item.RecipeId, out var saved) ||
                saved.ModelId != generator.ModelId ||
                saved.InputHash != item.InputHash)
            .ToArray();

        var providerInputs = 0;
        var batches = 0;
        foreach (var batch in pending.Chunk(batchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var generated = new ConcurrentDictionary<string, Vector>(StringComparer.Ordinal);

            await Parallel.ForEachAsync(
                batch,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = maxConcurrency,
                    CancellationToken = cancellationToken
                },
                async (item, token) =>
                {
                    var values = await GenerateWithRetryAsync(
                        item.Text,
                        () =>
                        {
                            if (Interlocked.Increment(ref providerInputs) > maxInputs)
                            {
                                throw new InvalidOperationException("The provider input budget was exhausted.");
                            }
                        },
                        token);
                    generated[item.RecipeId] = EmbeddingVectorValidation.Create(values, Dimensions);
                });

            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var batchIds = batch.Select(item => item.RecipeId).ToArray();
                var lockedRecipes = await dbContext.Recipes
                    .FromSqlInterpolated($"""
                        SELECT * FROM "Recipes"
                        WHERE "Id" = ANY ({batchIds})
                        ORDER BY "Id"
                        FOR UPDATE
                        """)
                    .AsNoTracking()
                    .ToDictionaryAsync(recipe => recipe.Id, cancellationToken);
                if (lockedRecipes.Count != batch.Length ||
                    batch.Any(item =>
                        !lockedRecipes.TryGetValue(item.RecipeId, out var recipe) ||
                        GetInputHash(RecipeEmbeddingText.ForRecipe(recipe)) != item.InputHash))
                {
                    throw new InvalidOperationException(
                        "A recipe changed or was deleted during embedding generation; rerun the backfill.");
                }

                foreach (var item in batch)
                {
                    var embedding = existing.TryGetValue(item.RecipeId, out var saved)
                        ? saved
                        : new RecipeEmbedding { RecipeId = item.RecipeId };
                    embedding.Embedding = generated[item.RecipeId];
                    embedding.ModelId = generator.ModelId;
                    embedding.InputHash = item.InputHash;

                    if (!existing.ContainsKey(item.RecipeId))
                    {
                        dbContext.RecipeEmbeddings.Add(embedding);
                        existing.Add(item.RecipeId, embedding);
                    }
                }

                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                foreach (var item in batch)
                {
                    if (existing.TryGetValue(item.RecipeId, out var embedding))
                    {
                        dbContext.Entry(embedding).State = EntityState.Detached;
                    }
                }

                throw;
            }
            batches++;
        }

        return new EmbeddingBackfillResult(
            recipes.Count,
            pending.Length,
            recipes.Count - pending.Length,
            providerInputs,
            batches);
    }

    private async Task<float[]> GenerateWithRetryAsync(
        string text,
        Action countInput,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaximumAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            countInput();

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_requestTimeout);
            try
            {
                return await generator.GenerateAsync(text, deadline.Token).WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == MaximumAttempts)
                {
                    throw new TimeoutException("The embedding request exceeded its deadline.", ex);
                }

                await Task.Delay(RetryDelay, cancellationToken);
            }
            catch (TransientEmbeddingException) when (attempt < MaximumAttempts && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(RetryDelay, cancellationToken);
            }
            catch (TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt == MaximumAttempts)
                {
                    throw;
                }

                await Task.Delay(RetryDelay, cancellationToken);
            }
        }

        throw new InvalidOperationException("The embedding retry loop ended unexpectedly.");
    }

    private static string GetInputHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed record PendingEmbedding(string RecipeId, string Text, string InputHash);
}

public sealed record EmbeddingBackfillResult(
    int ExaminedRecipes,
    int EmbeddedRecipes,
    int SkippedRecipes,
    int ProviderInputs,
    int CommittedBatches);
