using System.Text;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Baseline;

internal sealed class LiveEvaluationEmbeddingGenerator(
    IRecipeEmbeddingGenerator inner,
    TimeProvider? timeProvider = null) : IRecipeEmbeddingGenerator
{
    public const int RecipeCount = 24;
    public const int QueryCount = 12;
    public const int MaxRecipeAttempts = RecipeCount * 2;
    public const int MaxAttempts = MaxRecipeAttempts + QueryCount;
    public const int MaxInputBytes = 128;
    public static readonly TimeSpan MinimumRequestSpacing = TimeSpan.FromMilliseconds(1250);
    public static readonly TimeSpan PhaseDeadline = TimeSpan.FromMinutes(3);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private long _lastStart;
    private int _active;

    public string ModelId => inner.ModelId;
    public int Dimensions => inner.Dimensions;
    public int Attempts { get; private set; }
    public int SubmittedInputBytes { get; private set; }
    public double LastRequestElapsedMs { get; private set; }

    public static int ValidateInput(string text)
    {
        var byteCount = Encoding.UTF8.GetByteCount(text);
        if (byteCount > MaxInputBytes)
        {
            throw new InvalidOperationException("An input exceeds the approved evaluation byte limit.");
        }

        return byteCount;
    }

    public async Task<float[]> GenerateAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var byteCount = ValidateInput(text);
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
        {
            throw new InvalidOperationException("Live evaluation embedding requests must be sequential.");
        }

        try
        {
            if (Attempts >= MaxAttempts)
            {
                throw new InvalidOperationException("The approved evaluation request budget was exhausted.");
            }

            if (Attempts > 0)
            {
                while (MinimumRequestSpacing - _time.GetElapsedTime(_lastStart) is { Ticks: > 0 } remaining)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)),
                        _time, cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            _lastStart = _time.GetTimestamp();
            Attempts++;
            SubmittedInputBytes += byteCount;
            var vector = await inner.GenerateAsync(text, cancellationToken);
            LastRequestElapsedMs = _time.GetElapsedTime(_lastStart).TotalMilliseconds;
            return vector;
        }
        finally
        {
            Volatile.Write(ref _active, 0);
        }
    }
}
