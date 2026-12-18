# Usage

Full setup, configuration, tests, and request examples for Recipe Search. See the [README](../README.md) for the overview and the [architecture](architecture.md) for design details.

## Prerequisites

- .NET 10 SDK
- A PostgreSQL database. The API applies EF Core migrations at startup, so the database must be reachable but needs no manual schema setup.
- An Azure OpenAI chat deployment to exercise the core multilingual interpretation capability. Anonymous invocation is disabled until explicitly enabled.
- Docker, only for the optional disposable database tests and [search benchmark](search-baseline.md).

## Configure

The API requires the database setting at startup. Configure the Azure OpenAI endpoint, key and deployment name to exercise the project's core AI interpretation path; the client resolves these values when the explicit anonymous-use opt-in is enabled. The opt-in defaults to `false`. Store the settings as user secrets for local development:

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
| `ReverseProxy:KnownProxies:0`, etc. | Optional trusted proxy IP addresses used to read `X-Forwarded-For` |

Environment variables work too, for example `AzureOpenAI__ApiKey` or `ConnectionStrings__DefaultConnection`. Never commit these values.

The migrations create the schema but do not load recipes. Add recipe rows to the database yourself before searching.

## Public API controls

- Search requests are limited to a 16 KiB body, a 500-character query, 20 ingredients of 100 characters each, a 35-character language and `top` from 1 to 50. Longer input returns `400`, or `413` for an oversized body.
- Each client IP is limited to 5 requests per minute **per application instance**; excess requests return `429`. Different instances do not share this rate limit.
- Forwarded client addresses are ignored by default. To use `X-Forwarded-For`, configure the exact trusted proxy IPs as `ReverseProxy__KnownProxies__0`, `ReverseProxy__KnownProxies__1`, etc., and prevent direct traffic from bypassing those proxies. Only one forwarding hop is accepted, for both client address and scheme. Behind an unconfigured proxy, clients may share the proxy's limit. IIS's existing local scheme forwarding is retained without accepting its forwarded client address by default. Automatic `ForwardedHeaders_Enabled=true` is rejected at startup because it trusts unspecified proxies.
- To protect the unauthenticated API, `AzureOpenAI__AllowAnonymousInterpretation` defaults to `false`. When the safety opt-in is enabled, PostgreSQL atomically reserves one attempt before each model call. At most 100 reservations per UTC day are shared by instances using the same database. `AzureOpenAI__DailyAttemptLimit` can lower that limit to any integer from 1 to 100; configure the same value on all instances. A committed reservation remains consumed even if the model call fails or is cancelled. Cancellation during reservation prevents inference from starting; if it races with the database commit, the reservation may still be consumed. The application does not decrement the quota to compensate. Reservations are charged when granted, so a call can cross the UTC-day boundary.
- The model client uses no automatic retries and one 15-second deadline covers quota reservation and model inference; each completion is capped at 150 output tokens. If the quota is exhausted, its database operation fails, or the AI call fails or times out, interpretation falls back to deterministic search terms. Recipe retrieval still requires the database. Client cancellation is propagated.

The quota is an **attempt limit, not a monetary spending cap**. It applies only to updated instances sharing the same database, not other clients or deployments using the Azure resource. Database restores, inconsistent instance settings, deployment overlap, token counts, model prices and other Azure charges can affect costs. Keep anonymous model invocation disabled until the migration, rollout, proxy configuration and quota behavior are verified. The API applies migrations automatically at startup. The [architecture record](architecture.md#shared-postgresql-quota-and-concurrency) documents the table, reservation transaction, concurrency guarantees and failure behavior.

For illustration only, assume GPT-4.1-mini regional Standard in East US, 100 model calls per day for 30 days, and no cached input. The [Microsoft retail price meters](<https://prices.azure.com/api/retail/prices?$filter=armRegionName%20eq%20%27eastus%27%20and%20contains(meterName%2C%27gpt%204.1%20mini%27)>) were checked on 18 December 2026 and list $0.44 per million input tokens and $1.76 per million output tokens. At 2,000 input and 150 output tokens per call, the calculation is `3,000 × (2,000 × $0.44 + 150 × $1.76) / 1,000,000`, or approximately **$3.43 per 30 days**. At a hypothetical 300 input and 50 output tokens per call, the same calculation gives **$0.66 per 30 days**.

These are scenarios, not measurements, maximums or quotes. The application limits request size, not input tokens to 2,000, and a different model, usage mix, region, pricing agreement or cached input changes the result. Taxes, hosting and other Azure usage are excluded. Check [Azure OpenAI pricing](https://azure.microsoft.com/en-us/pricing/details/azure-openai/) and Azure cost monitoring for the actual deployment.

## Run

```bash
dotnet restore
dotnet build
dotnet run --project src/RecipeSearch.Api
```

The API starts with deterministic interpretation unless `AzureOpenAI:AllowAnonymousInterpretation` is explicitly enabled. To exercise multilingual AI interpretation, configure the Azure OpenAI settings above and enable the flag only in a controlled environment with the quota and proxy assumptions understood.

The `http` launch profile listens on `http://localhost:5064` and the `https` profile on `https://localhost:7288`. Swagger UI is at:

```text
http://localhost:5064/swagger
```

A hosted demo is linked from the [README](../README.md).

## Test

```bash
dotnet test RecipeSearch.sln -c Release
```

The tests cover search behavior, input and rate limits, deterministic fallback, model-attempt handling and the shared quota. Pull requests to `main` run the tests with a disposable PostgreSQL service in CI.

To run the PostgreSQL quota test locally, start a disposable database (the API itself does not need to be containerized):

```bash
docker run --rm --name recipe-search-quota-test -e POSTGRES_DB=recipe_search_test -e POSTGRES_USER=recipe_test -e POSTGRES_PASSWORD=recipe_test -p 127.0.0.1:55432:5432 -d postgres:16-alpine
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
