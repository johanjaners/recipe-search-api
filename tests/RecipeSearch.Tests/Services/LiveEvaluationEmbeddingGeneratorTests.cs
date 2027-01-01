using RecipeSearch.Baseline;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Tests.Services;

public class LiveEvaluationEmbeddingGeneratorTests
{
    [Fact]
    public async Task ProviderFailuresCountTowardTheHardAttemptAndByteBudget()
    {
        var time = new ManualClock();
        var provider = new FakeProvider { FailFirst = true };
        var generator = new LiveEvaluationEmbeddingGenerator(provider, time);
        var input = new string('\u00e9', 64);

        await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateAsync(input + "a"));
        Assert.Equal(0, provider.Calls);
        await Assert.ThrowsAsync<TransientEmbeddingException>(() => generator.GenerateAsync(input));
        for (var i = 1; i < 60; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(1250));
            await generator.GenerateAsync(input);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateAsync(input));
        Assert.Equal(60, provider.Calls);
        Assert.Equal(7_680, generator.SubmittedInputBytes);
    }

    [Fact]
    public async Task RequestsRespectMinimumSpacingAndCancelBeforeProviderDispatch()
    {
        var provider = new FakeProvider();
        var generator = new LiveEvaluationEmbeddingGenerator(provider);
        await generator.GenerateAsync("fish");

        using var cancellation = new CancellationTokenSource();
        var pending = generator.GenerateAsync("curry", cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, provider.Calls);

        await generator.GenerateAsync("curry");
        Assert.Equal(2, provider.Calls);
        Assert.True(TimeProvider.System.GetElapsedTime(provider.FirstStart, provider.LastStart) >=
            TimeSpan.FromMilliseconds(1250));
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }

    private sealed class FakeProvider : IRecipeEmbeddingGenerator
    {
        public string ModelId => "test";
        public int Dimensions => 1536;
        public bool FailFirst { get; init; }
        public int Calls { get; private set; }
        public long FirstStart { get; private set; }
        public long LastStart { get; private set; }

        public Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
        {
            LastStart = TimeProvider.System.GetTimestamp();
            if (++Calls == 1)
            {
                FirstStart = LastStart;
                if (FailFirst)
                {
                    throw new TransientEmbeddingException("Synthetic failure", new TimeoutException());
                }
            }

            return Task.FromResult(new float[] { 1 });
        }
    }
}
