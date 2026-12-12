using RecipeSearch.Application.Interfaces;
using RecipeSearch.Domain.Models;

namespace RecipeSearch.Infrastructure.AI;

public class DeterministicQueryInterpretationService : IQueryInterpretationService
{
    private static readonly char[] Separators = [' ', ',', '.', '!', '?', ';', ':', '\n', '\r', '\t'];

    public Task<InterpretedQuery> InterpretAsync(
        RecipeSearchQuery query,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Interpret(query));

    public static InterpretedQuery Interpret(RecipeSearchQuery query)
    {
        var keywords = query.OriginalQuery
            .ToLowerInvariant()
            .Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Where(x => x.Length > 2)
            .Distinct()
            .ToList();

        return new InterpretedQuery
        {
            Ingredients = query.Ingredients,
            Keywords = keywords,
            TranslatedQuery = query.OriginalQuery,
            DetectedLanguage = query.Language
        };
    }
}
