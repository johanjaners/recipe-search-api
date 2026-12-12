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
}