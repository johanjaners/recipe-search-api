using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Net;
using Azure.AI.OpenAI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RecipeSearch.Domain.Models;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Tests.Services;

public class AiAttemptGuardTests
{
    private sealed class RecordingHandler(Func<CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return send(cancellationToken);
        }
    }

    private static AzureOpenAiQueryInterpretationService CreateService(IAiAttemptQuota quota, RecordingHandler handler)
    {
        var options = new AzureOpenAIClientOptions
        {
            Transport = new HttpClientPipelineTransport(new HttpClient(handler))
        };
        var chat = new AzureChatClient("https://example.invalid", "synthetic-key", "test", quota, options);
        return new AzureOpenAiQueryInterpretationService(chat, NullLogger<AzureOpenAiQueryInterpretationService>.Instance);
    }

    private static RecipeSearchQuery Query() => new()
    {
        Ingredients = ["fish"],
        OriginalQuery = "fish",
        Language = "en",
        Top = 5
    };

    [Fact]
    public async Task AvailableQuota_SendsOneRequestAndReturnsModelOutput()
    {
        var quota = new Mock<IAiAttemptQuota>();
        quota.Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"id":"test","object":"chat.completion","created":1,"model":"test",
                 "choices":[{"index":0,"message":{"role":"assistant",
                 "content":"{\"ingredients\":[\"salmon\"],\"keywords\":[],\"translatedQuery\":\"salmon\",\"detectedLanguage\":\"en\"}"},
                 "finish_reason":"stop"}]}
                """)
        }));

        var result = await CreateService(quota.Object, handler).InterpretAsync(Query());

        Assert.Contains("salmon", result.Ingredients);
        Assert.Equal(1, handler.Calls);
        quota.Verify(x => x.TryAcquireAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExhaustedQuota_FallsBackWithoutSending()
    {
        var quota = new Mock<IAiAttemptQuota>();
        quota.Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("Unexpected request"));

        var result = await CreateService(quota.Object, handler).InterpretAsync(Query());

        Assert.Contains("fish", result.Ingredients);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task UnavailableQuota_FallsBackWithoutSending()
    {
        var quota = new Mock<IAiAttemptQuota>();
        quota.Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Synthetic unavailable store"));
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("Unexpected request"));

        var result = await CreateService(quota.Object, handler).InterpretAsync(Query());

        Assert.Contains("fish", result.Ingredients);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task ModelFailure_DoesNotRetryAndFallsBack(HttpStatusCode status)
    {
        var quota = new Mock<IAiAttemptQuota>();
        quota.Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent("""{"error":{"message":"synthetic failure"}}""")
        }));

        var result = await CreateService(quota.Object, handler).InterpretAsync(Query());

        Assert.Contains("fish", result.Ingredients);
        Assert.Equal(1, handler.Calls);
        quota.Verify(x => x.TryAcquireAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesWithoutSending()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var quota = new Mock<IAiAttemptQuota>();
        quota.Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(token => Task.FromCanceled<bool>(token));
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("Unexpected request"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateService(quota.Object, handler).InterpretAsync(Query(), cancellation.Token));

        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Deadline_StopsTheAttemptAndFallsBack()
    {
        var quota = new Mock<IAiAttemptQuota>();
        quota.Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var handler = new RecordingHandler(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var elapsed = Stopwatch.StartNew();
        var result = await CreateService(quota.Object, handler).InterpretAsync(Query());

        Assert.Contains("fish", result.Ingredients);
        Assert.Equal(1, handler.Calls);
        Assert.InRange(elapsed.Elapsed, TimeSpan.FromSeconds(14), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Deadline_DoesNotWaitForAnUnresponsiveQuotaOrSendAfterItReturns()
    {
        var pendingQuota = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var quota = new Mock<IAiAttemptQuota>();
        quota.Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>())).Returns(pendingQuota.Task);
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("Unexpected request"));

        var elapsed = Stopwatch.StartNew();
        var result = await CreateService(quota.Object, handler).InterpretAsync(Query());
        Assert.InRange(elapsed.Elapsed, TimeSpan.FromSeconds(14), TimeSpan.FromSeconds(30));
        Assert.Contains("fish", result.Ingredients);
        pendingQuota.SetResult(true);
        await Task.Delay(100);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CancellationDuringModelCall_StopsWithoutAnotherAttempt()
    {
        var quota = new Mock<IAiAttemptQuota>();
        quota.Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHandler(async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var cancellation = new CancellationTokenSource();
        var request = CreateService(quota.Object, handler).InterpretAsync(Query(), cancellation.Token);
        await started.Task;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        Assert.Equal(1, handler.Calls);
    }
}
