using Microsoft.EntityFrameworkCore;
using RecipeSearch.Application.Interfaces;
using RecipeSearch.Domain.Models;

namespace RecipeSearch.Api.Data;

public class EfRecipeRepository(RecipeDbContext dbContext) : IRecipeRepository
{
    public async Task<IReadOnlyList<Recipe>> GetAllAsync(
        CancellationToken cancellationToken = default) =>
        await AllRecipes().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Recipe>> GetCandidatesAsync(
        InterpretedQuery query,
        CancellationToken cancellationToken = default) =>
        await CandidateQuery(query).ToListAsync(cancellationToken);

    public IQueryable<Recipe> CandidateQuery(InterpretedQuery query)
    {
        var inputs = query.Ingredients.Concat(query.Keywords).ToArray();
        if (inputs.Length == 0 || inputs.Any(input =>
                string.IsNullOrWhiteSpace(input) || input.Any(character => character < ' ' || character > '~')))
        {
            return AllRecipes();
        }

        var terms = query.Ingredients
            .SelectMany(ingredient => ingredient.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Concat(query.Keywords)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Non-ASCII rows are retained because PostgreSQL and .NET can use different case mappings.
        return dbContext.Recipes.FromSqlInterpolated($"""
            SELECT r.* FROM "Recipes" AS r
            WHERE current_setting('server_encoding') <> 'UTF8'
                OR octet_length(r."Name") <> char_length(r."Name")
                OR octet_length(r."IngredientsRaw") <> char_length(r."IngredientsRaw")
                OR octet_length(r."Ingredients"::text) <> char_length(r."Ingredients"::text)
                OR EXISTS (
                    SELECT 1 FROM unnest({terms}) AS t(term)
                    WHERE strpos(lower(r."Name" COLLATE "C"), lower(t.term COLLATE "C")) > 0
                        OR strpos(lower(r."IngredientsRaw" COLLATE "C"), lower(t.term COLLATE "C")) > 0
                        OR EXISTS (
                            SELECT 1 FROM jsonb_array_elements_text(r."Ingredients") AS i(value)
                            WHERE strpos(lower(i.value COLLATE "C"), lower(t.term COLLATE "C")) > 0
                        )
                )
            """)
            .AsNoTracking()
            .OrderBy(recipe => recipe.Id);
    }

    private IQueryable<Recipe> AllRecipes() =>
        dbContext.Recipes.AsNoTracking().OrderBy(recipe => recipe.Id);
}
