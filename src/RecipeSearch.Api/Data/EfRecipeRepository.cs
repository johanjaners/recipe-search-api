using Microsoft.EntityFrameworkCore;
using RecipeSearch.Application.Interfaces;
using RecipeSearch.Domain.Models;

namespace RecipeSearch.Api.Data;

public class EfRecipeRepository(RecipeDbContext dbContext) : IRecipeRepository
{
    public async Task<IReadOnlyList<Recipe>> GetAllAsync(
        CancellationToken cancellationToken = default) =>
        await dbContext.Recipes
            .AsNoTracking()
            .OrderBy(recipe => recipe.Id)
            .ToListAsync(cancellationToken);
}
