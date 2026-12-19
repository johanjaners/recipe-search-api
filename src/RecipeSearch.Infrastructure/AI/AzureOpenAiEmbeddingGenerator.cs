using Azure.AI.OpenAI;
using System.ClientModel;
using System.ClientModel.Primitives;

namespace RecipeSearch.Infrastructure.AI;

public sealed class AzureOpenAiEmbeddingGenerator : IRecipeEmbeddingGenerator
{
    private readonly OpenAI.Embeddings.EmbeddingClient _client;
    private readonly TimeSpan _requestTimeout;

    public AzureOpenAiEmbeddingGenerator(
        string endpoint,
        string apiKey,
        string deploymentName,
        string modelId,
        int dimensions,
        TimeSpan? requestTimeout = null)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri) ||
            endpointUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The Azure OpenAI endpoint must be an absolute HTTPS URI.", nameof(endpoint));
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("The Azure OpenAI API key is required.", nameof(apiKey));
        }

        if (string.IsNullOrWhiteSpace(deploymentName) || string.IsNullOrWhiteSpace(modelId))
        {
            throw new ArgumentException("The embedding deployment and model identity are required.");
        }

        if (dimensions is < 1 or > 2000)
        {
            throw new ArgumentOutOfRangeException(nameof(dimensions), "Vector dimensions must be between 1 and 2000.");
        }

        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(20);
        if (_requestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        }

        var options = new AzureOpenAIClientOptions
        {
            RetryPolicy = new ClientRetryPolicy(0)
        };
        var client = new AzureOpenAIClient(endpointUri, new ApiKeyCredential(apiKey), options);

        _client = client.GetEmbeddingClient(deploymentName);
        ModelId = $"{deploymentName}:{modelId}:dimensions-{dimensions}";
        if (ModelId.Length > 200)
        {
            throw new ArgumentException("The embedding model identity must not exceed 200 characters.", nameof(modelId));
        }

        Dimensions = dimensions;
    }

    public string ModelId { get; }
    public int Dimensions { get; }

    public async Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Embedding text must not be empty.", nameof(text));
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_requestTimeout);

        try
        {
            var result = await _client.GenerateEmbeddingAsync(text, cancellationToken: deadline.Token)
                .WaitAsync(deadline.Token);
            return result.Value.ToFloats().ToArray();
        }
        catch (ClientResultException ex) when (ex.Status == 408 || ex.Status == 429 || ex.Status >= 500)
        {
            throw new TransientEmbeddingException("Azure OpenAI returned a transient embedding error.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The Azure OpenAI embedding request exceeded its deadline.", ex);
        }
    }
}
