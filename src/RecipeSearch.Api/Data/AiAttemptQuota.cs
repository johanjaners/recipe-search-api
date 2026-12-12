namespace RecipeSearch.Api.Data;

public sealed class AiAttemptQuota
{
    public int Id { get; set; }
    public DateOnly UtcDay { get; set; }
    public int Attempts { get; set; }
}
