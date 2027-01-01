using RecipeSearch.Application.Interfaces;
using RecipeSearch.Domain.Models;

namespace RecipeSearch.Application.Services;

public class RecipeSearchService(
    IRecipeRepository recipeRepository,
    IQueryInterpretationService queryInterpretationService,
    IRecipeRankingService recipeRankingService,
    IRecipeVectorCandidateSearch? vectorCandidateSearch = null
    ) : IRecipeSearchService
{
    public const int MaxVectorCandidates = 5;

    public async Task<(InterpretedQuery Query, IReadOnlyList<RankedRecipeResult> Results)> SearchAsync(
        RecipeSearchQuery query,
        CancellationToken cancellationToken = default)
    {
        var interpretedQuery = await queryInterpretationService.InterpretAsync(query, cancellationToken);
        var recipes = await recipeRepository.GetAllAsync(cancellationToken);
        var rankedResults = recipeRankingService.Rank(recipes, interpretedQuery, query.Top);
        if (vectorCandidateSearch is null)
        {
            return (interpretedQuery, rankedResults);
        }

        var vectorCandidates = await vectorCandidateSearch.FindCandidatesAsync(
            interpretedQuery, Math.Min(query.Top, MaxVectorCandidates), cancellationToken);
        if (vectorCandidates.Count == 0)
        {
            return (interpretedQuery, rankedResults);
        }

        // RRF decides the order over the lexical top-N only; Score keeps its lexical meaning, so vector
        // candidates outside that shortlist are scored separately and score 0 only without a lexical match.
        var lexicalScores = rankedResults
            .DistinctBy(result => result.Recipe.Id, StringComparer.Ordinal)
            .ToDictionary(result => result.Recipe.Id, result => result.Score, StringComparer.Ordinal);
        var unscoredCandidates = vectorCandidates
            .Where(recipe => !lexicalScores.ContainsKey(recipe.Id))
            .DistinctBy(recipe => recipe.Id, StringComparer.Ordinal)
            .ToList();
        if (unscoredCandidates.Count > 0)
        {
            foreach (var result in recipeRankingService.Rank(unscoredCandidates, interpretedQuery, unscoredCandidates.Count))
            {
                lexicalScores[result.Recipe.Id] = result.Score;
            }
        }

        var fused = ReciprocalRankFusion.Fuse(rankedResults.Select(result => result.Recipe), vectorCandidates, query.Top)
            .Select(result => new RankedRecipeResult
            {
                Recipe = result.Recipe,
                Score = lexicalScores.GetValueOrDefault(result.Recipe.Id)
            })
            .ToList();

        return (interpretedQuery, fused);
    }
}