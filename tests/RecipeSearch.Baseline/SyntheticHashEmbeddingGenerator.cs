using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RecipeSearch.Api.Data;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Baseline;

internal sealed class SyntheticHashEmbeddingGenerator : IRecipeEmbeddingGenerator
{
    private static readonly Regex TokenSeparators = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);

    public string ModelId => "synthetic-hash-fixture-v1:dimensions-1536";
    public int Dimensions => RecipeEmbedding.Dimensions;

    public Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var vector = new float[Dimensions];
        var tokenCount = 0;
        foreach (var token in TokenSeparators.Split(text.ToLowerInvariant()).Where(token => token.Length > 0))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            var index = (int)(BinaryPrimitives.ReadUInt32LittleEndian(hash) % Dimensions);
            vector[index] += 1f;
            tokenCount++;
        }

        if (tokenCount == 0)
        {
            throw new ArgumentException("Synthetic embedding text must contain at least one token.", nameof(text));
        }

        var norm = Math.Sqrt(vector.Sum(value => (double)value * value));
        for (var index = 0; index < vector.Length; index++)
        {
            vector[index] = (float)(vector[index] / norm);
        }

        return Task.FromResult(vector);
    }
}
