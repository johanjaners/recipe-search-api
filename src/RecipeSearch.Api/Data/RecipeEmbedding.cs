using Pgvector;

namespace RecipeSearch.Api.Data;

public sealed class RecipeEmbedding
{
    public const int Dimensions = 1536;

    public string RecipeId { get; set; } = string.Empty;
    public Vector Embedding { get; set; } = null!;
    public string ModelId { get; set; } = string.Empty;
    public string InputHash { get; set; } = string.Empty;
}
