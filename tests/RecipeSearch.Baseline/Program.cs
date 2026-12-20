using Npgsql;
using RecipeSearch.Baseline;
using RecipeSearch.Infrastructure.AI;
using RecipeSearch.Api.Data;

var connectionString = Environment.GetEnvironmentVariable("RS_BASELINE_CONNECTION");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Set RS_BASELINE_CONNECTION to a disposable PostgreSQL database.");
}

IRecipeEmbeddingGenerator generator = new SyntheticHashEmbeddingGenerator();
var maxInputs = RecipeEmbeddingBackfill.MaximumInputsPerRun;
var recipeCount = maxInputs;
var connection = new NpgsqlConnectionStringBuilder(connectionString);
if (connection.Host != "127.0.0.1" ||
    connection.Database is not ("rs_baseline" or "recipe_search_test"))
{
    throw new InvalidOperationException(
        "The benchmark requires a disposable loopback baseline database.");
}

if (args.Length > 0)
{
    if (args.Length != 4 ||
        args[0] != "--live-azure" ||
        args[1] != "--confirm-live-model-spend" ||
        args[2] != "--max-inputs" ||
        !int.TryParse(args[3], out maxInputs))
    {
        throw new ArgumentException(
            "Live embeddings require --live-azure --confirm-live-model-spend --max-inputs <32..2016>.");
    }

    if (maxInputs is < 32 or > RecipeEmbeddingBackfill.MaximumInputsPerRun)
    {
        throw new ArgumentOutOfRangeException(nameof(maxInputs));
    }

    recipeCount = maxInputs / 2;
    generator = new AzureOpenAiEmbeddingGenerator(
        RequiredEnvironmentVariable("AZURE_OPENAI_ENDPOINT"),
        RequiredEnvironmentVariable("AZURE_OPENAI_API_KEY"),
        RequiredEnvironmentVariable("AZURE_OPENAI_EMBEDDING_DEPLOYMENT"),
        RequiredEnvironmentVariable("AZURE_OPENAI_EMBEDDING_MODEL_ID"),
        RecipeSearch.Api.Data.RecipeEmbedding.Dimensions);
}

await BaselineRunner.RunAsync(connectionString, generator, maxInputs, recipeCount);

static string RequiredEnvironmentVariable(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Set {name} before the explicitly approved live embedding run.");
