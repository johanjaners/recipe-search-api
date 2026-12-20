# Recipe Search API

An AI-powered multilingual recipe-search API that interprets natural-language food queries with Azure OpenAI, then returns explainable recipe rankings. This portfolio project demonstrates applied AI engineering with a bounded model path, shared PostgreSQL usage control, and deterministic retrieval and scoring.

## How it works

Azure OpenAI translates and normalizes free-text requests into English ingredients and recipe keywords. EF Core loads recipes from PostgreSQL, and a deterministic C# ranker scores them and returns the top results. Anonymous model calls are off by default and need an explicit opt-in plus a shared daily attempt quota; see [usage controls](docs/usage.md#public-api-controls) and the [quota architecture](docs/architecture.md#shared-postgresql-quota-and-concurrency).

```mermaid
flowchart LR
    C["Client"] --> A["ASP.NET Core API"]
    A --> I{"AI enabled and quota granted?"}
    I -->|Yes| O["Azure OpenAI interpretation"]
    I -->|"No, exhausted or failed"| D["Deterministic interpretation"]
    O --> T["Interpreted terms"]
    D --> T
    A --> P[("PostgreSQL via EF Core: recipes")]
    T --> R["C# ranker: score and sort"]
    P --> R
    R --> C
```

## Try it

- **Demo:** [Swagger UI](https://recipe-search-api-a8cwexa9fag3fyg2.westeurope-01.azurewebsites.net/swagger)
- **Run locally:** needs PostgreSQL; Azure OpenAI is optional and anonymous model calls stay off until enabled. Run `dotnet run --project src/RecipeSearch.Api` and open `http://localhost:5064/swagger`. See [setup and configuration](docs/usage.md#configure).

## Search path comparison

Two lexical retrieval paths share the same C# ranker: loading every recipe, versus filtering in PostgreSQL and loading only candidates.

On a synthetic corpus of 2,006 recipes, filtering cut candidates from 2,006 to 2 or 3 per query and returned identical ranked results. Combined retrieval and ranking latency was mixed: at p50, filtering was faster in one of four cases, slower in two, and about equal in one. The application therefore **uses the full-corpus path by default**; filtering is benchmark-only. The [benchmark report](docs/search-baseline.md) has the workload, timings, and limits.

An exact pgvector cosine path is also benchmark-only. Its current fixture uses deterministic synthetic hash vectors, not Azure OpenAI embeddings, so it is only a storage and query-plumbing check.

## Documentation

- [Architecture](docs/architecture.md): layers, query interpretation, shared quota transaction and concurrency, scoring rules, request flow, and deployment dependencies.
- [Usage](docs/usage.md): setup, configuration, tests, and request examples.
- [Search benchmark](docs/search-baseline.md): method, results, and reproduction steps.

## Limitations

- Retrieval loads the full recipe set before ranking.
- There is no production semantic search; exact vector retrieval is benchmark-only and has no live-model relevance evidence.
- Exclusions in a query, such as "no peanuts", are not enforced.
