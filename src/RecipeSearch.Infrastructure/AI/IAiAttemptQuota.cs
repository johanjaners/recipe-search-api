namespace RecipeSearch.Infrastructure.AI;

public interface IAiAttemptQuota
{
    Task<bool> TryAcquireAsync(CancellationToken cancellationToken);
}
