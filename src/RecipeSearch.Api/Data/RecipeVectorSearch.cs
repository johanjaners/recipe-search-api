using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using RecipeSearch.Domain.Models;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Api.Data;

public sealed class RecipeVectorSearch(
    RecipeDbContext dbContext,
    IRecipeEmbeddingGenerator generator)
{
    public async Task<IReadOnlyList<RecipeVectorSearchResult>> SearchAsync(
        InterpretedQuery query,
        int top = 5,
        CancellationToken cancellationToken = default)
    {
        if (top is < 1 or > 5)
        {
            throw new ArgumentOutOfRangeException(nameof(top), "The internal vector benchmark is limited to top 5.");
        }

        if (string.IsNullOrWhiteSpace(generator.ModelId) || generator.Dimensions != RecipeEmbedding.Dimensions)
        {
            throw new InvalidOperationException("The query embedding model identity or dimension is incompatible.");
        }

        await EnsureCompatibleModelAsync(generator.ModelId, cancellationToken);
        var text = RecipeEmbeddingText.ForQuery(query);
        var vectorValues = await generator.GenerateAsync(text, cancellationToken);
        return await FindCandidatesAsync(vectorValues, generator.ModelId, top, cancellationToken);
    }

    public async Task<IReadOnlyList<RecipeVectorSearchResult>> FindCandidatesAsync(
        float[] queryValues,
        string modelId,
        int top = 5,
        CancellationToken cancellationToken = default)
    {
        if (top is < 1 or > 5)
        {
            throw new ArgumentOutOfRangeException(nameof(top), "The internal vector benchmark is limited to top 5.");
        }

        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw new InvalidOperationException("The query embedding model identity is required.");
        }

        var vector = EmbeddingVectorValidation.Create(queryValues, RecipeEmbedding.Dimensions);

        await EnsureCompatibleModelAsync(modelId, cancellationToken);

        return await dbContext.RecipeEmbeddings
            .AsNoTracking()
            .Where(embedding => embedding.ModelId == modelId)
            .Join(
                dbContext.Recipes.AsNoTracking(),
                embedding => embedding.RecipeId,
                recipe => recipe.Id,
                (embedding, recipe) => new { Embedding = embedding.Embedding, Recipe = recipe })
            .Select(result => new
            {
                result.Recipe,
                Distance = result.Embedding.CosineDistance(vector)
            })
            .OrderBy(result => result.Distance)
            .ThenBy(result => result.Recipe.Id)
            .Take(top)
            .Select(result => new RecipeVectorSearchResult(result.Recipe, result.Distance))
            .ToListAsync(cancellationToken);
    }

    private async Task EnsureCompatibleModelAsync(string modelId, CancellationToken cancellationToken)
    {
        if (await dbContext.RecipeEmbeddings.AsNoTracking()
                .AnyAsync(embedding => embedding.ModelId != modelId, cancellationToken))
        {
            throw new InvalidOperationException(
                "Recipe embeddings use an incompatible model identity; re-embed the fixture before searching.");
        }
    }
}

public sealed record RecipeVectorSearchResult(Recipe Recipe, double Distance);
