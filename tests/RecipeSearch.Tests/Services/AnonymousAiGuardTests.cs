using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RecipeSearch.Api.Extensions;
using RecipeSearch.Application.Interfaces;
using RecipeSearch.Domain.Models;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Tests.Services;

public class AnonymousAiGuardTests
{
    private sealed class FakeChatClient : IChatClient
    {
        public int Calls { get; private set; }

        public Task<string> GetCompletionAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult("""{"ingredients":["fish"],"keywords":[],"translatedQuery":"","detectedLanguage":"en"}""");
        }
    }

    private static (ServiceProvider Provider, FakeChatClient Chat) Build(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var chat = new FakeChatClient();
        var repository = new Mock<IRecipeRepository>();
        repository
            .Setup(x => x.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Recipe>
            {
                new() { Id = "1", Name = "Fish Curry", IngredientsRaw = "fish", Ingredients = ["fish"] }
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IChatClient>(chat);
        services.AddSingleton(repository.Object);
        services.AddApplicationServices(configuration);
        return (services.BuildServiceProvider(), chat);
    }

    [Fact]
    public async Task Search_ByDefault_MakesNoAzureCalls_AndStillReturnsResults()
    {
        var (provider, chat) = Build([]);
        using var scope = provider.CreateScope();

        var (_, results) = await scope.ServiceProvider.GetRequiredService<IRecipeSearchService>().SearchAsync(
            new RecipeSearchQuery { Ingredients = ["fish"], OriginalQuery = "spicy fish", Language = "en", Top = 5 });

        Assert.Equal(0, chat.Calls);
        Assert.Single(results);
    }

    [Fact]
    public async Task Search_WhenOwnerOptsIn_UsesAzure()
    {
        var (provider, chat) = Build(new() { ["AzureOpenAI:AllowAnonymousInterpretation"] = "true" });
        using var scope = provider.CreateScope();

        await scope.ServiceProvider.GetRequiredService<IRecipeSearchService>().SearchAsync(
            new RecipeSearchQuery { Ingredients = ["fish"], OriginalQuery = "fish", Language = "en", Top = 5 });

        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public void HybridRetrieval_ByDefault_RegistersNoEmbeddingPath()
    {
        var services = new ServiceCollection();
        services.AddHybridRetrieval(new ConfigurationBuilder().Build());

        Assert.DoesNotContain(services, service =>
            service.ServiceType == typeof(IRecipeVectorCandidateSearch) ||
            service.ServiceType == typeof(IRecipeEmbeddingGenerator));
    }

    [Fact]
    public void HybridRetrieval_WhenEnabledWithoutEmbeddingSettings_FailsAtStartup()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureOpenAI:AllowAnonymousHybridRetrieval"] = "true",
            ["AzureOpenAI:Endpoint"] = "https://example.invalid",
            ["AzureOpenAI:ApiKey"] = "synthetic-key"
        }).Build();

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddHybridRetrieval(configuration));
        Assert.Equal("Missing AzureOpenAI:EmbeddingDeploymentName", error.Message);
    }
}
