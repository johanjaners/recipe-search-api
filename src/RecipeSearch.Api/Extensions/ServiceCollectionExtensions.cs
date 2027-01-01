using RecipeSearch.Api.Data;
using RecipeSearch.Application.Interfaces;
using RecipeSearch.Application.Services;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Api.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddAzureOpenAI(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddSingleton<IChatClient>(sp =>
        {
            var endpoint = configuration["AzureOpenAI:Endpoint"]
                ?? throw new InvalidOperationException("Missing AzureOpenAI:Endpoint");

            var apiKey = configuration["AzureOpenAI:ApiKey"]
                ?? throw new InvalidOperationException("Missing AzureOpenAI:ApiKey");

            var deployment = configuration["AzureOpenAI:DeploymentName"]
                ?? throw new InvalidOperationException("Missing AzureOpenAI:DeploymentName");

            return new AzureChatClient(endpoint, apiKey, deployment, sp.GetRequiredService<IAiAttemptQuota>());
        });

        return services;
    }

    // The API has no authentication and its rate limiter is per instance, so Azure OpenAI
    // is reachable only when the owner explicitly opts in; otherwise search is deterministic.
    public static IServiceCollection AddApplicationServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        if (configuration.GetValue<bool>("AzureOpenAI:AllowAnonymousInterpretation"))
        {
            services.AddScoped<IQueryInterpretationService, AzureOpenAiQueryInterpretationService>();
        }
        else
        {
            services.AddScoped<IQueryInterpretationService, DeterministicQueryInterpretationService>();
        }

        services.AddScoped<IRecipeRankingService, RecipeRankingService>();
        services.AddScoped<IRecipeSearchService, RecipeSearchService>();

        return services;
    }

    // Query embeddings are another anonymous Azure OpenAI call, so hybrid retrieval is off unless
    // the owner opts in; each embedding attempt reserves the shared daily quota first.
    public static IServiceCollection AddHybridRetrieval(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("AzureOpenAI:AllowAnonymousHybridRetrieval"))
        {
            return services;
        }

        var endpoint = Required(configuration, "AzureOpenAI:Endpoint");
        var apiKey = Required(configuration, "AzureOpenAI:ApiKey");
        var deployment = Required(configuration, "AzureOpenAI:EmbeddingDeploymentName");
        var modelId = Required(configuration, "AzureOpenAI:EmbeddingModelId");
        var embeddingGenerator = new AzureOpenAiEmbeddingGenerator(
            endpoint, apiKey, deployment, modelId, RecipeEmbedding.Dimensions,
            FallbackRecipeVectorCandidateSearch.Deadline);

        services.AddSingleton<IRecipeEmbeddingGenerator>(sp =>
            new QuotaGuardedEmbeddingGenerator(embeddingGenerator, sp.GetRequiredService<IAiAttemptQuota>()));
        services.AddScoped<RecipeVectorSearch>();
        services.AddScoped<IRecipeVectorCandidateSearch, FallbackRecipeVectorCandidateSearch>();

        return services;
    }

    private static string Required(IConfiguration configuration, string key) =>
        string.IsNullOrWhiteSpace(configuration[key])
            ? throw new InvalidOperationException($"Missing {key}")
            : configuration[key]!;
}