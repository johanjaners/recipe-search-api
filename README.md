# Recipe Search API

Find recipes from a list of ingredients or a free-text question, with optional AI-assisted translation and transparent scoring.

## How it works

An ASP.NET Core API receives the request and can use Azure OpenAI to translate and normalize it into English ingredients and keywords. EF Core loads recipes from PostgreSQL, and a deterministic C# ranker scores them and returns the top results. The unauthenticated API uses deterministic interpretation by default. AI requires an explicit opt-in and a shared daily attempt quota; see [usage controls](docs/usage.md#public-api-controls). AI is used only for interpretation, so ranking is repeatable and unit-testable.

```mermaid
flowchart LR
    C["Client"] --> A["ASP.NET Core API"]
    A --> Q[("PostgreSQL: AI attempt quota")]
    Q --> O["Azure OpenAI: optional interpretation"]
    A --> P[("PostgreSQL via EF Core: load recipes")]
    A --> R["C# ranker: score and sort"]
    R --> C
```

## Try it

- **Demo:** [Swagger UI](https://recipe-search-api-a8cwexa9fag3fyg2.westeurope-01.azurewebsites.net/swagger)
- **Run locally:** needs PostgreSQL; Azure OpenAI is optional. Run `dotnet run --project src/RecipeSearch.Api` and open `http://localhost:5064/swagger`. See [setup and configuration](docs/usage.md#configure).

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
