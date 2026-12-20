using RecipeSearch.Domain.Models;

namespace RecipeSearch.Infrastructure.AI;

public static class RecipeEmbeddingText
{
    public static string ForRecipe(Recipe recipe) =>
        Format(recipe.Name, recipe.IngredientsRaw);

    public static string ForQuery(InterpretedQuery query)
    {
        var details = string.Join(
            '\n',
            query.Ingredients.Concat(query.Keywords)
                .Select(value => value.Trim())
                .Where(value => value.Length > 0));
        var title = string.IsNullOrWhiteSpace(query.TranslatedQuery) ? string.Empty : query.TranslatedQuery;
        return Format(title, details);
    }

    private static string Format(string title, string details)
    {
        var normalizedTitle = title.Trim();
        var normalizedDetails = string.Join(
            '\n',
            details.Split('\n')
                .Select(value => value.Trim())
                .Where(value => value.Length > 0));
        var text = string.Join('\n', new[] { normalizedTitle, normalizedDetails }
            .Where(value => value.Length > 0));
        return string.IsNullOrWhiteSpace(text)
            ? throw new ArgumentException("Embedding text must contain a title or details.")
            : text;
    }
}
