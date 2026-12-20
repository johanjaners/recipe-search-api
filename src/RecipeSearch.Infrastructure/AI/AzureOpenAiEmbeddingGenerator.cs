using Azure.AI.OpenAI;
using System.ClientModel;
using System.ClientModel.Primitives;
using OpenAI.Embeddings;
using System.Net.Http;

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
        TimeSpan? requestTimeout = null,
        AzureOpenAIClientOptions? clientOptions = null)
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

        var modelParts = modelId.Split(':', 2);
        if (modelParts.Length != 2 || string.IsNullOrWhiteSpace(modelParts[1]) ||
            modelParts[0] is not ("text-embedding-3-small" or "text-embedding-3-large") ||
            dimensions != 1536)
        {
            throw new ArgumentException(
                "Use text-embedding-3-small:<version> or text-embedding-3-large:<version> with 1536 dimensions.",
                nameof(modelId));
        }

        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(20);
        if (_requestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        }

        clientOptions ??= new AzureOpenAIClientOptions();
        clientOptions.RetryPolicy = new ClientRetryPolicy(0);
        var client = new AzureOpenAIClient(endpointUri, new ApiKeyCredential(apiKey), clientOptions);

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
            var result = await _client.GenerateEmbeddingAsync(
                    text, new EmbeddingGenerationOptions { Dimensions = Dimensions }, deadline.Token)
                .WaitAsync(deadline.Token);
            return result.Value.ToFloats().ToArray();
        }
        catch (ClientResultException ex) when (
            ex.Status == 0 || ex.Status == 408 || ex.Status == 429 || ex.Status >= 500)
        {
            throw new TransientEmbeddingException("Azure OpenAI returned a transient embedding error.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new TransientEmbeddingException("The Azure OpenAI embedding request failed before a response.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The Azure OpenAI embedding request exceeded its deadline.", ex);
        }
    }
}
