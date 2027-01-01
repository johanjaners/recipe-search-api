using Microsoft.Extensions.Configuration;
using Npgsql;
using RecipeSearch.Baseline;
using RecipeSearch.Infrastructure.AI;
using RecipeSearch.Api.Data;

var connectionString = Environment.GetEnvironmentVariable("RS_BASELINE_CONNECTION");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Set RS_BASELINE_CONNECTION to a disposable PostgreSQL database.");
}

var connection = new NpgsqlConnectionStringBuilder(connectionString);
if (connection.Host != "127.0.0.1" ||
    connection.Database is not ("rs_baseline" or "recipe_search_test"))
{
    throw new InvalidOperationException(
        "The benchmark requires a disposable loopback baseline database.");
}

var (compareSemantic, live) = args switch
{
    [] => (false, false),
    ["--compare-semantic"] => (true, false),
    ["--compare-semantic", "--live-azure", "--confirm-live-model-spend"] => (true, true),
    _ => throw new ArgumentException(
        "Use no arguments for the historical baseline, --compare-semantic for the offline comparison, " +
        "or --compare-semantic --live-azure --confirm-live-model-spend for the explicitly approved live comparison.")
};

IRecipeEmbeddingGenerator generator = new SyntheticHashEmbeddingGenerator();
if (live)
{
    var endpoint = Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT");
    var apiKey = Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY");
    if (endpoint is null && apiKey is null)
    {
        var secrets = new ConfigurationBuilder().AddUserSecrets<RecipeDbContext>(optional: true).Build();
        endpoint = secrets["AzureOpenAI:Endpoint"];
        apiKey = secrets["AzureOpenAI:ApiKey"];
    }
    else if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey))
    {
        throw new InvalidOperationException("Set both AZURE_OPENAI_ENDPOINT and AZURE_OPENAI_API_KEY, or use the existing API user secrets.");
    }

    generator = new LiveEvaluationEmbeddingGenerator(new AzureOpenAiEmbeddingGenerator(
        RequireSetting(endpoint, "AzureOpenAI:Endpoint in the API user secrets"),
        RequireSetting(apiKey, "AzureOpenAI:ApiKey in the API user secrets"),
        RequiredEnvironmentVariable("AZURE_OPENAI_EMBEDDING_DEPLOYMENT"),
        RequiredEnvironmentVariable("AZURE_OPENAI_EMBEDDING_MODEL_ID"),
        RecipeEmbedding.Dimensions));
}

await BaselineRunner.RunAsync(connectionString, generator, compareSemantic);

static string RequiredEnvironmentVariable(string name) =>
    RequireSetting(Environment.GetEnvironmentVariable(name), name);

static string RequireSetting(string? value, string name) =>
    !string.IsNullOrWhiteSpace(value)
        ? value
        : throw new InvalidOperationException($"Configure {name} before the explicitly approved live embedding run.");
