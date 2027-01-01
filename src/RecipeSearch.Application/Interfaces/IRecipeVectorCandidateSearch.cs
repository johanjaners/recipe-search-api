using RecipeSearch.Domain.Models;

namespace RecipeSearch.Application.Interfaces;

public interface IRecipeVectorCandidateSearch
{
    // Returns an empty list when vector retrieval is unavailable so search can keep lexical results.
    Task<IReadOnlyList<Recipe>> FindCandidatesAsync(
        InterpretedQuery query,
        int top,
        CancellationToken cancellationToken = default);
}
