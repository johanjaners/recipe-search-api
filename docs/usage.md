# Usage

Full setup, configuration, tests, and request examples for Recipe Search. See the [README](../README.md) for the overview and the [architecture](architecture.md) for design details.

## Prerequisites

- .NET 10 SDK
- A PostgreSQL database. The API applies EF Core migrations at startup, so the database must be reachable but needs no manual schema setup.
- An Azure OpenAI chat deployment.
- Docker, only to run the [search benchmark](search-baseline.md).

## Configure

The API reads the following settings and fails at startup (database) or on first use (Azure OpenAI) if one is missing. Store them as user secrets for local development:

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

Environment variables work too, for example `AzureOpenAI__ApiKey` or `ConnectionStrings__DefaultConnection`. Never commit these values.

The migrations create the schema but do not load recipes. Add recipe rows to the database yourself before searching.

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

The unit tests cover search orchestration, ranking order, zero-score filtering, the top limit, and stronger-match priority. Pull requests to `main` run the same command in CI.

The latency benchmark and its disposable PostgreSQL setup are documented in [search-baseline.md](search-baseline.md#reproduce).

## Search endpoint

`POST /api/Recipe/search`

| Field | Type | Notes |
| --- | --- | --- |
| `ingredients` | string list | Optional if `query` is set |
| `query` | string | Optional if `ingredients` is set |
| `language` | string | Language of the input; defaults to `en` |
| `top` | integer | Number of results, 1 to 50; defaults to 10 |

A request needs at least one ingredient or a non-blank query. Otherwise, and for a `top` outside 1 to 50, the API returns `400`. Requests are rate-limited to 5 per minute, and further requests receive `429`.

The response contains `normalizedIngredients`, `normalizedKeywords`, and `results`. Each result has `id`, `name`, `ingredients`, `url`, `prepTime`, `cookTime`, `source`, and `score`.

### Ingredient list in another language

```bash
curl -X POST http://localhost:5064/api/Recipe/search \
  -H "Content-Type: application/json" \
  -d '{"ingredients": ["kyckling", "ris"], "query": "", "language": "sv", "top": 5}'
```

Expected normalized terms in the response:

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

Expected normalized terms in the response (the model output can vary):

```json
{
    "normalizedIngredients": ["fish", "coconut milk"],
    "normalizedKeywords": ["spicy"]
}
```
