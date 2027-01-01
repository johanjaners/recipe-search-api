namespace RecipeSearch.Infrastructure.AI;

// Public query embeddings debit the same daily attempt quota as chat interpretation.
public sealed class QuotaGuardedEmbeddingGenerator(
    IRecipeEmbeddingGenerator inner,
    IAiAttemptQuota quota) : IRecipeEmbeddingGenerator
{
    public string ModelId => inner.ModelId;
    public int Dimensions => inner.Dimensions;

    public async Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Embedding text must not be empty.", nameof(text));
        }

        // Cancellation cleanup can outlive the caller; a late reservation must not start a model call.
        if (!await quota.TryAcquireAsync(cancellationToken).WaitAsync(cancellationToken))
        {
            throw new AiQuotaExceededException();
        }

        return await inner.GenerateAsync(text, cancellationToken);
    }
}
