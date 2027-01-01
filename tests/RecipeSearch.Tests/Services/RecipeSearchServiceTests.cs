using Moq;
using RecipeSearch.Application.Interfaces;
using RecipeSearch.Application.Services;
using RecipeSearch.Domain.Models;

namespace RecipeSearch.Tests.Services;

public class RecipeSearchServiceTests
{
    [Fact]
    public async Task SearchAsync_ShouldInterpretQuery_GetRecipes_AndReturnRankedResults()
    {
        var inputQuery = new RecipeSearchQuery
        {
            Ingredients = new List<string> { "fish" },
            OriginalQuery = "spicy fish",
            Language = "en",
            Top = 10
        };

        var interpretedQuery = new InterpretedQuery
        {
            Ingredients = new List<string> { "fish" },
            Keywords = new List<string> { "spicy" },
            TranslatedQuery = "spicy fish",
            DetectedLanguage = "en"
        };

        var recipes = new List<Recipe>
        {
            new()
            {
                Id = "1",
                Name = "Fish Curry",
                IngredientsRaw = "fish\nchili",
                Ingredients = new List<string> { "fish", "chili" }
            }
        };

        var rankedResults = new List<RankedRecipeResult>
        {
            new()
            {
                Recipe = recipes[0],
                Score = 7
            }
        };

        var interpretationServiceMock = new Mock<IQueryInterpretationService>();
        interpretationServiceMock
            .Setup(x => x.InterpretAsync(inputQuery, It.IsAny<CancellationToken>()))
            .ReturnsAsync(interpretedQuery);

        var repositoryMock = new Mock<IRecipeRepository>();
        repositoryMock
            .Setup(x => x.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(recipes);

        var rankingServiceMock = new Mock<IRecipeRankingService>();
        rankingServiceMock
            .Setup(x => x.Rank(recipes, interpretedQuery, inputQuery.Top))
            .Returns(rankedResults);

        var service = new RecipeSearchService(
            repositoryMock.Object,
            interpretationServiceMock.Object,
            rankingServiceMock.Object);

        var (query, results) = await service.SearchAsync(inputQuery);

        Assert.Equal(interpretedQuery, query);
        Assert.Single(results);
        Assert.Equal("1", results[0].Recipe.Id);
        Assert.Equal(7, results[0].Score);

        interpretationServiceMock.Verify(
            x => x.InterpretAsync(inputQuery, It.IsAny<CancellationToken>()),
            Times.Once);

        repositoryMock.Verify(
            x => x.GetAllAsync(It.IsAny<CancellationToken>()),
            Times.Once);

        rankingServiceMock.Verify(
            x => x.Rank(recipes, interpretedQuery, inputQuery.Top),
            Times.Once);
    }

    [Fact]
    public async Task SearchAsync_ShouldPassTopValueToRankingService()
    {
        var inputQuery = new RecipeSearchQuery
        {
            Ingredients = new List<string> { "fish" },
            OriginalQuery = "fish curry",
            Language = "en",
            Top = 3
        };

        var interpretedQuery = new InterpretedQuery
        {
            Ingredients = new List<string> { "fish" },
            Keywords = new List<string> { "curry" },
            TranslatedQuery = "fish curry",
            DetectedLanguage = "en"
        };

        var recipes = new List<Recipe>
        {
            new() { Id = "1", Name = "Fish Curry", Ingredients = new List<string> { "fish" } }
        };

        var rankedResults = new List<RankedRecipeResult>();

        var interpretationServiceMock = new Mock<IQueryInterpretationService>();
        interpretationServiceMock
            .Setup(x => x.InterpretAsync(inputQuery, It.IsAny<CancellationToken>()))
            .ReturnsAsync(interpretedQuery);

        var repositoryMock = new Mock<IRecipeRepository>();
        repositoryMock
            .Setup(x => x.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(recipes);

        var rankingServiceMock = new Mock<IRecipeRankingService>();
        rankingServiceMock
            .Setup(x => x.Rank(recipes, interpretedQuery, 3))
            .Returns(rankedResults);

        var service = new RecipeSearchService(
            repositoryMock.Object,
            interpretationServiceMock.Object,
            rankingServiceMock.Object);

        await service.SearchAsync(inputQuery);

        rankingServiceMock.Verify(
            x => x.Rank(recipes, interpretedQuery, 3),
            Times.Once);
    }

    [Fact]
    public async Task SearchAsync_WithVectorCandidates_FusesRanksAndKeepsLexicalScores()
    {
        var fish = new Recipe { Id = "fish", Name = "Fish Curry" };
        var beef = new Recipe { Id = "beef", Name = "Beef Tacos" };
        var minced = new Recipe { Id = "minced", Name = "Minced Meat Pie" };
        var (service, _) = CreateHybridService(
            [new() { Recipe = fish, Score = 8 }, new() { Recipe = beef, Score = 4 }],
            [minced, beef]);

        var (_, results) = await service.SearchAsync(new RecipeSearchQuery { Top = 3 });

        Assert.Equal(["beef", "fish", "minced"], results.Select(result => result.Recipe.Id));
        Assert.Equal([4, 8, 0], results.Select(result => result.Score));
    }

    [Fact]
    public async Task SearchAsync_VectorCandidateBelowLexicalTop_KeepsLexicalScoreWithoutJoiningShortlist()
    {
        var recipes = new List<Recipe>
        {
            new() { Id = "a", Name = "Beef Stew", Ingredients = ["beef"] },
            new() { Id = "b", Name = "Beef Tacos", Ingredients = ["beef"] },
            new() { Id = "c", Name = "Chili", Ingredients = ["beef"] },
            new() { Id = "d", Name = "Lasagna", Ingredients = ["ground beef"] },
            new() { Id = "e", Name = "Pancakes", Ingredients = ["flour"] }
        };
        var interpretation = new Mock<IQueryInterpretationService>();
        interpretation.Setup(x => x.InterpretAsync(It.IsAny<RecipeSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InterpretedQuery { Ingredients = ["beef"] });
        var repository = new Mock<IRecipeRepository>();
        repository.Setup(x => x.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(recipes);
        var vectorSearch = new Mock<IRecipeVectorCandidateSearch>();
        vectorSearch.Setup(x => x.FindCandidatesAsync(
                It.IsAny<InterpretedQuery>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([recipes[3], recipes[4]]);
        var service = new RecipeSearchService(
            repository.Object, interpretation.Object, new RecipeRankingService(), vectorSearch.Object);

        var (_, results) = await service.SearchAsync(new RecipeSearchQuery { Top = 3 });

        // Lexical top 3 is a, b, c; d ranks fourth lexically (score 4) and enters through vector rank 1.
        // Had d joined the lexical shortlist, its fused score would exceed a's.
        Assert.Equal(["a", "d", "b"], results.Select(result => result.Recipe.Id));
        Assert.Equal([8, 4, 8], results.Select(result => result.Score));
    }

    [Fact]
    public async Task SearchAsync_WithoutVectorCandidates_ReturnsLexicalResultsUnchanged()
    {
        var lexical = new List<RankedRecipeResult>
        {
            new() { Recipe = new Recipe { Id = "b" }, Score = 8 },
            new() { Recipe = new Recipe { Id = "a" }, Score = 8 }
        };
        var (service, vectorSearch) = CreateHybridService(lexical, []);

        var (_, results) = await service.SearchAsync(new RecipeSearchQuery { Top = 20 });

        Assert.Same(lexical, results);
        vectorSearch.Verify(x => x.FindCandidatesAsync(
            It.IsAny<InterpretedQuery>(), RecipeSearchService.MaxVectorCandidates, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static (RecipeSearchService Service, Mock<IRecipeVectorCandidateSearch> VectorSearch) CreateHybridService(
        List<RankedRecipeResult> lexical, IReadOnlyList<Recipe> vector)
    {
        var interpretation = new Mock<IQueryInterpretationService>();
        interpretation.Setup(x => x.InterpretAsync(It.IsAny<RecipeSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InterpretedQuery());
        var repository = new Mock<IRecipeRepository>();
        repository.Setup(x => x.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var ranking = new Mock<IRecipeRankingService>();
        ranking.Setup(x => x.Rank(It.IsAny<IReadOnlyList<Recipe>>(), It.IsAny<InterpretedQuery>(), It.IsAny<int>()))
            .Returns(lexical);
        var vectorSearch = new Mock<IRecipeVectorCandidateSearch>();
        vectorSearch.Setup(x => x.FindCandidatesAsync(
                It.IsAny<InterpretedQuery>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(vector);
        return (new RecipeSearchService(repository.Object, interpretation.Object, ranking.Object, vectorSearch.Object),
            vectorSearch);
    }
}