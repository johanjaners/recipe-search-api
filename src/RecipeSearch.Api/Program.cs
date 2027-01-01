using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector.EntityFrameworkCore;
using RecipeSearch.Api;
using RecipeSearch.Api.Data;
using RecipeSearch.Api.Extensions;
using RecipeSearch.Application.Interfaces;
using RecipeSearch.Infrastructure.AI;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddUserSecrets<Program>();

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Missing ConnectionStrings:DefaultConnection");
}

var dailyLimit = builder.Configuration.GetValue("AzureOpenAI:DailyAttemptLimit", 100);
if (dailyLimit is < 1 or > 100)
{
    throw new InvalidOperationException("AzureOpenAI:DailyAttemptLimit must be between 1 and 100.");
}

var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
dataSourceBuilder.UseVector();
builder.Services.AddSingleton(_ => dataSourceBuilder.Build());
builder.Services.AddDbContext<RecipeDbContext>((services, options) =>
    options.UseNpgsql(
        services.GetRequiredService<NpgsqlDataSource>(),
        postgres => postgres.UseVector()));
builder.Services.AddSingleton<IAiAttemptQuota>(services =>
    new PostgresAiAttemptQuota(services.GetRequiredService<NpgsqlDataSource>(), dailyLimit));
builder.Services.AddRequestControls(builder.Configuration);

builder.Services.AddAzureOpenAI(builder.Configuration);
builder.Services.AddApplicationServices(builder.Configuration);
builder.Services.AddHybridRetrieval(builder.Configuration);
builder.Services.AddScoped<IRecipeRepository, EfRecipeRepository>();

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<RecipeDbContext>();
    await StartupMigrations.ApplyAsync(dbContext);
}

app.UseSwagger();
app.UseSwaggerUI();
app.UseRequestControlsForwarding();
app.UseHttpsRedirection();
app.UseRateLimiter();
app.MapControllers().RequireRateLimiting("api");
app.Run();