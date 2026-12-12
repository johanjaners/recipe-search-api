# Recipe Search API

Find recipes from a list of ingredients or a free-text question in any language, ranked by a transparent scoring rule.

## How it works

An ASP.NET Core API receives the request and asks Azure OpenAI to translate and normalize it into English ingredients and keywords. EF Core loads recipes from PostgreSQL, and a deterministic C# ranker scores them and returns the top results. The API is unauthenticated, so Azure OpenAI is called only when `AzureOpenAI:AllowAnonymousInterpretation` is `true`; by default queries use deterministic keyword splitting. AI is used only for interpretation, so ranking is repeatable and unit-testable.

```mermaid
flowchart LR
    C["Client"] --> A["ASP.NET Core API"]
    A --> O["Azure OpenAI: interpret query"]
    A --> P[("PostgreSQL via EF Core: load recipes")]
    A --> R["C# ranker: score and sort"]
    R --> C
```

## Try it

- **Demo:** [Swagger UI](https://recipe-search-api-a8cwexa9fag3fyg2.westeurope-01.azurewebsites.net/swagger)
- **Run locally:** needs a PostgreSQL database and an Azure OpenAI deployment; then `dotnet run --project src/RecipeSearch.Api` and open `http://localhost:5064/swagger`. See [setup and configuration](docs/usage.md#configure).

## Search path comparison

Two retrieval paths share the same C# ranker: loading every recipe, versus filtering in PostgreSQL and loading only candidates.

On a synthetic corpus of 2,006 recipes, filtering cut candidates from 2,006 to 2 or 3 per query and returned identical ranked results. Combined retrieval and ranking latency was mixed: at p50, filtering was faster in one of four cases, slower in two, and about equal in one. The application therefore **uses the full-corpus path by default**; filtering is benchmark-only. The [benchmark report](docs/search-baseline.md) has the workload, timings, and limits.

## Documentation

- [Architecture](docs/architecture.md): layers, query interpretation, scoring rules, request flow, and deployment dependencies.
- [Usage](docs/usage.md): setup, configuration, tests, and request examples.
- [Search benchmark](docs/search-baseline.md): method, results, and reproduction steps.

## Limitations

- Retrieval loads the full recipe set before ranking.
- Ranking is rule-based; there is no semantic search.
- Exclusions in a query, such as "no peanuts", are not enforced.
