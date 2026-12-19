using Pgvector;

namespace RecipeSearch.Api.Data;

public static class EmbeddingVectorValidation
{
    public static Vector Create(float[] values, int expectedDimensions)
    {
        if (values.Length != expectedDimensions)
        {
            throw new ArgumentException(
                $"Embedding dimension mismatch: expected {expectedDimensions}, received {values.Length}.",
                nameof(values));
        }

        var squaredNorm = 0d;
        foreach (var value in values)
        {
            if (!float.IsFinite(value))
            {
                throw new ArgumentException("Embedding values must be finite.", nameof(values));
            }

            squaredNorm += (double)value * value;
        }

        if (squaredNorm <= 0d)
        {
            throw new ArgumentException("Embedding vectors must have a non-zero norm.", nameof(values));
        }

        return new Vector(values);
    }
}
