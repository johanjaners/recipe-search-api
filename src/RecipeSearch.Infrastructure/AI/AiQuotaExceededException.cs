namespace RecipeSearch.Infrastructure.AI;

public sealed class AiQuotaExceededException : Exception
{
    public AiQuotaExceededException() : base("The daily AI attempt quota is exhausted.")
    {
    }
}
