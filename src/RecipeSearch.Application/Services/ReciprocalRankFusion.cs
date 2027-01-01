using RecipeSearch.Domain.Models;

namespace RecipeSearch.Application.Services;

public static class ReciprocalRankFusion
{
    public const int RankConstant = 60;

    public static IReadOnlyList<FusedRecipeResult> Fuse(
        IEnumerable<Recipe> lexical, IEnumerable<Recipe> vector, int top)
    {
        var results = new Dictionary<string, FusedRecipeResult>(StringComparer.Ordinal);
        AddRanks(lexical);
        AddRanks(vector);
        return results.Values
            .OrderByDescending(result => result.Score)
            .ThenBy(result => result.Recipe.Id, StringComparer.Ordinal)
            .Take(top)
            .ToArray();

        void AddRanks(IEnumerable<Recipe> recipes)
        {
            var rank = 0;
            foreach (var recipe in recipes.DistinctBy(recipe => recipe.Id, StringComparer.Ordinal))
            {
                var priorScore = results.TryGetValue(recipe.Id, out var prior) ? prior.Score : 0;
                results[recipe.Id] = new FusedRecipeResult(recipe, priorScore + 1.0 / (RankConstant + ++rank));
            }
        }
    }
}

public sealed record FusedRecipeResult(Recipe Recipe, double Score);
