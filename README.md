# Recipe Search API

An AI-powered multilingual recipe-search API that interprets natural-language food queries with Azure OpenAI, then returns explainable recipe rankings. This portfolio project demonstrates applied AI engineering with a bounded model path, shared PostgreSQL usage control, and deterministic retrieval and scoring.

## How it works

Azure OpenAI is the core multilingual query interpreter: it translates and normalizes free-text requests into English ingredients and recipe keywords. The Application service orchestrates interpretation, EF Core retrieves recipes from PostgreSQL, and a deterministic C# ranker returns explainable top results. Because the public API is unauthenticated, anonymous model calls are disabled by default and require an explicit safety opt-in plus a shared daily attempt quota. This safety switch controls anonymous runtime access; Azure OpenAI remains the project's defining AI feature. See [architecture and quota behavior](docs/architecture.md#shared-postgresql-quota-and-concurrency) and [usage controls](docs/usage.md#public-api-controls).

```mermaid
flowchart LR
    C["Client"] --> A["ASP.NET Core API<br/>bounded requests"]
    A --> S["Application<br/>search orchestration"]
    S --> G{"Anonymous AI enabled?"}
    G -->|Yes| Q["Postgres quota adapter<br/>reserve one daily attempt"]
    Q -->|Granted| O["Azure OpenAI<br/>multilingual interpretation"]
    O --> T["Interpreted query terms"]
    G -->|No| D["Deterministic interpretation"]
    Q -->|Exhausted or unavailable| D
    O -->|Failure or timeout| D
    D --> T
    T --> R["Deterministic C# ranker"]
    Q -->|Atomic reservation| P[("PostgreSQL<br/>shared quota + recipes")]
    P -->|Recipe rows via EF Core| R
    R --> C
```

## Try it

- **Demo:** [Swagger UI](https://recipe-search-api-a8cwexa9fag3fyg2.westeurope-01.azurewebsites.net/swagger)
- **Run locally:** PostgreSQL runs the API; configure Azure OpenAI to exercise its core multilingual interpretation path. Anonymous model calls remain off until explicitly enabled. Run `dotnet run --project src/RecipeSearch.Api` and open `http://localhost:5064/swagger`. See [setup and configuration](docs/usage.md#configure).

## Search path comparison

Two retrieval paths share the same C# ranker: loading every recipe, versus filtering in PostgreSQL and loading only candidates.

On a synthetic corpus of 2,006 recipes, filtering cut candidates from 2,006 to 2 or 3 per query and returned identical ranked results. Combined retrieval and ranking latency was mixed: at p50, filtering was faster in one of four cases, slower in two, and about equal in one. The application therefore **uses the full-corpus path by default**; filtering is benchmark-only. The [benchmark report](docs/search-baseline.md) has the workload, timings, and limits.

## Documentation

- [Architecture](docs/architecture.md): AI capability, layer boundaries, shared quota transaction/concurrency, scoring rules, request flow, and deployment dependencies.
- [Usage](docs/usage.md): setup, configuration, tests, and request examples.
- [Search benchmark](docs/search-baseline.md): method, results, and reproduction steps.

## Limitations

- Retrieval loads the full recipe set before ranking.
- Ranking is rule-based; there is no semantic search.
- Exclusions in a query, such as "no peanuts", are not enforced.
