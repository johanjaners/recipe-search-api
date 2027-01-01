# Usage

Full setup, configuration, tests, and request examples for Recipe Search. See the [README](../README.md) for the overview and the [architecture](architecture.md) for design details.

## Prerequisites

- .NET 10 SDK
- A PostgreSQL database. API startup applies migrations through the quota migration; the vector migration used by the benchmark and optional hybrid retrieval requires separate approval and application (see [deployment migrations](deployment.md#migrations)).
- An Azure OpenAI chat deployment, only when AI interpretation is enabled.
- Docker, only for the optional disposable database tests and [search benchmark](search-baseline.md).

## Configure

The API requires the database setting at startup. The Azure OpenAI settings are required only when AI interpretation is enabled. Store them as user secrets for local development:

```bash
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "<postgresql-connection-string>" --project src/RecipeSearch.Api
dotnet user-secrets set "AzureOpenAI:Endpoint" "<endpoint>" --project src/RecipeSearch.Api
dotnet user-secrets set "AzureOpenAI:ApiKey" "<api-key>" --project src/RecipeSearch.Api
dotnet user-secrets set "AzureOpenAI:DeploymentName" "<deployment-name>" --project src/RecipeSearch.Api
```

| Setting | Purpose |
| --- | --- |
| `ConnectionStrings:DefaultConnection` | PostgreSQL connection string |
| `AzureOpenAI:Endpoint` | Azure OpenAI resource endpoint |
| `AzureOpenAI:ApiKey` | Azure OpenAI API key |
| `AzureOpenAI:DeploymentName` | Chat model deployment name |
| `AzureOpenAI:AllowAnonymousInterpretation` | `false` by default; `true` enables anonymous AI subject to the controls below |
| `AzureOpenAI:DailyAttemptLimit` | Shared daily AI attempt limit, 1–100; defaults to 100 |
| `AzureOpenAI:AllowAnonymousHybridRetrieval` | `false` by default; `true` adds query embeddings and [hybrid retrieval](semantic-search.md#default-off-hybrid-retrieval) |
| `AzureOpenAI:EmbeddingDeploymentName`, `AzureOpenAI:EmbeddingModelId` | Embedding deployment and versioned model, for example `text-embedding-3-large:1`; required only for hybrid retrieval |
| `ReverseProxy:KnownProxies:0`, etc. | Optional trusted proxy IP addresses used to read `X-Forwarded-For` |

Environment variables work too, for example `AzureOpenAI__ApiKey` or `ConnectionStrings__DefaultConnection`. Never commit these values.

The migrations create the schema but do not load recipes. Add recipe rows to the database yourself before searching.

## Public API controls

| Control | Limit | Behavior |
| --- | --- | --- |
| Request size | 16 KiB body, 500-character query, 20 ingredients of 100 characters, 35-character language, `top` 1-50 | `400`, or `413` for an oversized body |
| Rate limit | 5 requests per minute per client IP, per instance | `429`. Instances do not share it |
| Anonymous AI | `AzureOpenAI__AllowAnonymousInterpretation`, default `false` | Deterministic search terms when off |
| Daily AI attempts | `AzureOpenAI__DailyAttemptLimit`, 1-100, default 100, shared per database | Deterministic search terms when exhausted |
| Model call | 15-second deadline for quota and model, 150 output tokens, no retries | Deterministic search terms on failure or timeout |
| Hybrid retrieval | `AzureOpenAI__AllowAnonymousHybridRetrieval`, default `false`; one quota attempt per query embedding, 5-second deadline, no retries | Lexical results when off, exhausted, failing, or without stored vectors |

- Set the same `DailyAttemptLimit` on all instances.
- Forwarded client addresses are ignored by default. To trust `X-Forwarded-For`, set the exact proxy IPs as `ReverseProxy__KnownProxies__0`, `__1`, etc. One forwarding hop is accepted. `ForwardedHeaders_Enabled=true` is rejected at startup.
- Recipe retrieval always requires the database.
- The quota is an **attempt limit, not a monetary cap**. It excludes other users of the Azure resource, and token counts and model prices still affect cost.
- Keep anonymous AI off until the migration, proxy configuration and quota behavior are verified. See [quota architecture](architecture.md#shared-postgresql-quota-and-concurrency).
For illustration only, assume GPT-4.1-mini regional Standard in East US, 100 model calls per day for 30 days, and no cached input. The [Microsoft retail price meters](<https://prices.azure.com/api/retail/prices?$filter=armRegionName%20eq%20%27eastus%27%20and%20contains(meterName%2C%27gpt%204.1%20mini%27)>) listed $0.44 per million input tokens and $1.76 per million output tokens on 12 December 2026. At 2,000 input and 150 output tokens per call, the calculation is `3,000 × (2,000 × $0.44 + 150 × $1.76) / 1,000,000`, or approximately **$3.43 per 30 days**. At a hypothetical 300 input and 50 output tokens per call, the same calculation gives **$0.66 per 30 days**.

These are scenarios, not measurements, maximums or quotes. The application limits request size, not input tokens to 2,000, and a different model, usage mix, region, pricing agreement or cached input changes the result. Taxes, hosting and other Azure usage are excluded. Check [Azure OpenAI pricing](https://azure.microsoft.com/en-us/pricing/details/azure-openai/) and Azure cost monitoring for the actual deployment.

## Run

```bash
dotnet restore
dotnet build
dotnet run --project src/RecipeSearch.Api
```

The `http` launch profile listens on `http://localhost:5064` and the `https` profile on `https://localhost:7288`. Swagger UI is at:

```text
http://localhost:5064/swagger
```

A hosted demo is linked from the [README](../README.md).

## Test

```bash
dotnet test RecipeSearch.sln -c Release
```

The tests cover search behavior, input and rate limits, deterministic fallback, model-attempt handling, the shared quota, and exact pgvector migration/search behavior. Pull requests to `main` run the tests with a disposable pgvector-enabled PostgreSQL service in CI.

To run the PostgreSQL quota test locally, start a disposable database (the API itself does not need to be containerized):

```bash
docker run --rm --name recipe-search-quota-test -e POSTGRES_DB=recipe_search_test -e POSTGRES_USER=recipe_test -e POSTGRES_PASSWORD=recipe_test -p 127.0.0.1:55432:5432 -d pgvector/pgvector:pg17@sha256:5b07d56d9dff59b4dcfa6bb385f1870c9c4a2f30389bab4444e8d361e0739061
export RECIPE_TEST_POSTGRES='Host=127.0.0.1;Port=55432;Database=recipe_search_test;Username=recipe_test;Password=recipe_test'
dotnet test RecipeSearch.sln -c Release
docker stop recipe-search-quota-test
```

Wait for PostgreSQL to be ready before running the tests. These are synthetic test credentials. The test only accepts the loopback host and database name above and creates and drops its own isolated schema. Without the variable it is reported as skipped locally; in CI the variable is required.

The latency benchmark and its disposable PostgreSQL setup are documented in [search-baseline.md](search-baseline.md#reproduce).

## Search endpoint

`POST /api/Recipe/search`

| Field | Type | Notes |
| --- | --- | --- |
| `ingredients` | string list | Optional if `query` is set; up to 20 items, 100 characters each |
| `query` | string | Optional if `ingredients` is set; up to 500 characters |
| `language` | string | Language of the input; defaults to `en`, up to 35 characters |
| `top` | integer | Number of results, 1 to 50; defaults to 10 |

A request needs at least one ingredient or a non-blank query. Otherwise, and for an invalid limit, the API returns `400`. See [public API controls](#public-api-controls) for `413` and `429` responses.

The response contains `normalizedIngredients`, `normalizedKeywords`, and `results`. Each result has `id`, `name`, `ingredients`, `url`, `prepTime`, `cookTime`, `source`, and `score`.

### Ingredient list in another language

```bash
curl -X POST http://localhost:5064/api/Recipe/search \
  -H "Content-Type: application/json" \
  -d '{"ingredients": ["kyckling", "ris"], "query": "", "language": "sv", "top": 5}'
```

With AI enabled and quota available, expected normalized terms include:

```json
{
    "normalizedIngredients": ["chicken", "rice"]
}
```

### Multilingual free text

```bash
curl -X POST http://localhost:5064/api/Recipe/search \
  -H "Content-Type: application/json" \
  -d '{"ingredients": [], "query": "Jag vill laga något starkt med fisk och kokosmjölk", "language": "sv", "top": 5}'
```

With AI enabled and quota available, expected normalized terms include (model output can vary):

```json
{
    "normalizedIngredients": ["fish", "coconut milk"],
    "normalizedKeywords": ["spicy"]
}
```
