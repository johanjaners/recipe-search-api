using RecipeSearch.Application.Services;
using RecipeSearch.Baseline;
using RecipeSearch.Domain.Models;

namespace RecipeSearch.Tests.Services;

public class SearchBaselineTests
{
    [Fact]
    public void LabeledCasesPreserveCurrentOrdering()
    {
        var ranker = new RecipeRankingService();
        foreach (var item in BaselineFixture.Cases)
        {
            var ids = ranker.Rank(BaselineFixture.Recipes, item.Query, BaselineFixture.Top)
                .Select(result => result.Recipe.Id);
            Assert.Equal(item.ExpectedBaselineIds, ids);
        }
    }

    [Fact]
    public void TwelveLabeledCasesCoverEachCategoryWithKnownRecipes()
    {
        Assert.Equal(12, BaselineFixture.Cases.Count);
        Assert.Equal(["exact", "swedish", "synonym"],
            BaselineFixture.Cases.Select(item => item.Category).Distinct().Order());
        var recipeIds = BaselineFixture.Recipes.Select(recipe => recipe.Id).ToHashSet();
        Assert.All(BaselineFixture.Cases, item =>
        {
            Assert.NotEmpty(item.RelevantIds);
            Assert.All(item.RelevantIds, id => Assert.Contains(id, recipeIds));
        });
    }

    [Fact]
    public void HardExclusionCaseExposesUnsupportedConstraint()
    {
        var item = Assert.Single(BaselineFixture.Cases, item => item.Label == "hard-exclusion");
        var results = new RecipeRankingService().Rank(BaselineFixture.Recipes, item.Query, BaselineFixture.Top);
        Assert.Contains(results, result => result.Recipe.Id == "003" &&
            result.Recipe.Ingredients.Contains(item.ExcludedIngredient));
        Assert.DoesNotContain("003", item.RelevantIds);
    }

    [Fact]
    public void FusionRewardsAgreementOncePerPathAndBreaksTiesById()
    {
        var a = new Recipe { Id = "a" };
        var b = new Recipe { Id = "b" };
        var c = new Recipe { Id = "c" };
        var d = new Recipe { Id = "d" };

        var fused = ReciprocalRankFusion.Fuse([b, b, c, d], [a, c], top: 3);

        Assert.Equal(["c", "a", "b"], fused.Select(result => result.Recipe.Id));
        Assert.Equal(2d / 62, fused[0].Score);
        Assert.Equal(1d / 61, fused[1].Score);
        Assert.Equal(fused[1].Score, fused[2].Score);
    }

    [Fact]
    public void FusionPreservesVectorOrderForAnEmptyLexicalResult()
    {
        var vector = new Recipe[] { new() { Id = "b" }, new() { Id = "a" } };

        var fused = ReciprocalRankFusion.Fuse([], vector, top: 5);

        Assert.Equal(["b", "a"], fused.Select(result => result.Recipe.Id));
    }
}
