using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Azure.AI.OpenAI;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Tests.Services;

public sealed class AzureOpenAiEmbeddingGeneratorTests
{
    [Fact]
    public async Task GenerateAsync_SendsConfiguredDimensionsAndParsesResponse()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(SuccessResponse()));
        var generator = CreateGenerator(handler);

        var values = await generator.GenerateAsync("fish curry");

        Assert.Equal(1536, values.Length);
        Assert.All(values, value => Assert.Equal(0.25f, value));
        Assert.Equal(1, handler.Calls);
        Assert.Contains("/openai/deployments/test-deployment/embeddings", handler.RequestUri!.AbsolutePath);
        using var request = JsonDocument.Parse(handler.RequestBody!);
        Assert.Equal(1536, request.RootElement.GetProperty("dimensions").GetInt32());
        Assert.Contains("fish curry", request.RootElement.GetProperty("input").ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task GenerateAsync_MapsTransientResponsesWithoutSdkRetries(HttpStatusCode status)
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(ErrorResponse(status)));
        var generator = CreateGenerator(handler);

        await Assert.ThrowsAsync<TransientEmbeddingException>(() => generator.GenerateAsync("fish"));

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task GenerateAsync_MapsNoResponseTransportFailureAsTransient()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("Synthetic connection reset.")));
        var generator = CreateGenerator(handler);

        await Assert.ThrowsAsync<TransientEmbeddingException>(() => generator.GenerateAsync("fish"));

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task GenerateAsync_DoesNotMapClientErrorsAsTransient()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(ErrorResponse(HttpStatusCode.BadRequest)));
        var generator = CreateGenerator(handler);

        await Assert.ThrowsAsync<ClientResultException>(() => generator.GenerateAsync("fish"));

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task GenerateAsync_PropagatesCallerCancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHandler(async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return SuccessResponse();
        });
        var generator = CreateGenerator(handler, requestTimeout: TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();

        var request = generator.GenerateAsync("fish", cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task GenerateAsync_StopsAtRequestDeadline()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHandler(async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return SuccessResponse();
        });
        var generator = CreateGenerator(handler, requestTimeout: TimeSpan.FromMilliseconds(250));

        var request = generator.GenerateAsync("fish");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<TimeoutException>(() => request);
        Assert.Equal(1, handler.Calls);
    }

    private static AzureOpenAiEmbeddingGenerator CreateGenerator(
        RecordingHandler handler,
        TimeSpan? requestTimeout = null)
    {
        var options = new AzureOpenAIClientOptions
        {
            Transport = new HttpClientPipelineTransport(new HttpClient(handler))
        };
        return new AzureOpenAiEmbeddingGenerator(
            "https://example.openai.azure.com",
            "synthetic-key",
            "test-deployment",
            "text-embedding-3-small:1",
            1536,
            requestTimeout,
            options);
    }

    private static HttpResponseMessage SuccessResponse()
    {
        var values = Enumerable.Repeat(0.25f, 1536).ToArray();
        var encoded = Convert.ToBase64String(MemoryMarshal.AsBytes(values.AsSpan()));
        var json = $$$"""
            {"object":"list","data":[{"object":"embedding","index":0,"embedding":"{{{encoded}}}"}],"model":"text-embedding-3-small","usage":{"prompt_tokens":1,"total_tokens":1}}
            """;
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage ErrorResponse(HttpStatusCode status) =>
        new(status)
        {
            Content = new StringContent("""{"error":{"message":"Synthetic error."}}""", Encoding.UTF8, "application/json")
        };

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public Uri? RequestUri { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            RequestUri = request.RequestUri;
            RequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return await send(request, cancellationToken);
        }
    }
}
