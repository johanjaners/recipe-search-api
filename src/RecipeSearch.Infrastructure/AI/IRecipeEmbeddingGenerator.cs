namespace RecipeSearch.Infrastructure.AI;

public interface IRecipeEmbeddingGenerator
{
    string ModelId { get; }
    int Dimensions { get; }

    Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default);
}

public sealed class TransientEmbeddingException(string message, Exception innerException)
    : Exception(message, innerException);
