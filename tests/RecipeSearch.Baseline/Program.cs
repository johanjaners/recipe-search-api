using RecipeSearch.Baseline;

var connectionString = Environment.GetEnvironmentVariable("RS_BASELINE_CONNECTION");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Set RS_BASELINE_CONNECTION to a disposable PostgreSQL database.");
}

await BaselineRunner.RunAsync(connectionString);
