using Microsoft.EntityFrameworkCore;
using RecipeSearch.Application.Interfaces;
using RecipeSearch.Domain.Models;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Api.Data;

public sealed class FallbackRecipeVectorCandidateSearch(
    RecipeDbContext dbContext,
    RecipeVectorSearch vectorSearch,
    IRecipeEmbeddingGenerator generator,
    ILogger<FallbackRecipeVectorCandidateSearch> logger) : IRecipeVectorCandidateSearch
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    public async Task<IReadOnlyList<Recipe>> FindCandidatesAsync(
        InterpretedQuery query,
        int top,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);

        try
        {
            // Skip the quota and provider when this deployment has no compatible stored vectors.
            if (!await dbContext.RecipeEmbeddings.AsNoTracking()
                    .AnyAsync(embedding => embedding.ModelId == generator.ModelId, deadline.Token))
            {
                return [];
            }

            var results = await vectorSearch.SearchAsync(query, top, deadline.Token);
            return results.Select(result => result.Recipe).ToArray();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Hybrid retrieval returned lexical results after {ExceptionType}.", ex.GetType().Name);
            return [];
        }
    }
}
