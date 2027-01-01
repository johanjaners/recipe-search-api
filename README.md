# Recipe Search API

Recipe Search is an ASP.NET Core API for finding recipes from ingredient lists or multilingual free-text queries. When enabled, Azure OpenAI interprets free text; EF Core loads recipes from PostgreSQL, and deterministic C# scoring ranks the results.

## How it works

When anonymous AI is enabled and its shared daily quota is available, Azure OpenAI translates and normalizes free-text requests into English ingredients and recipe keywords. Otherwise, the API uses deterministic interpretation. EF Core loads recipes from PostgreSQL, and a deterministic C# ranker scores and returns the top results. See [usage controls](docs/usage.md#public-api-controls) and the [quota architecture](docs/architecture.md#shared-postgresql-quota-and-concurrency).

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

In one warm run on a synthetic 2,006-recipe corpus, PostgreSQL filtering with the same C# ranker reduced candidates to 2–3 and preserved ordered results, but combined p50 latency was faster in one of four cases, slower in two, and roughly equal in one. The API therefore keeps full-corpus retrieval as its default; these small-fixture timings are not a production claim, and exclusions are still unsupported. See the [baseline](docs/search-baseline.md) for measurements and limits.

Hybrid retrieval combines lexical ranking with Azure OpenAI `text-embedding-3-large` vectors and exact pgvector search through reciprocal rank fusion. On 24 synthetic recipes and 12 labeled queries, it found all 17 relevant recipes in the top five, compared with 14 for lexical ranking, including synonyms such as "garbanzo beans" for chickpeas. It is available behind a default-off setting that shares the daily AI quota and falls back to lexical results. See the [live comparison](docs/search-baseline.md#live-azure-comparison) and [hybrid retrieval](docs/semantic-search.md#default-off-hybrid-retrieval).

## Documentation

- [Architecture](docs/architecture.md): application layers, query interpretation, quota behavior, scoring rules, and request flow.
- [Semantic search](docs/semantic-search.md): embedding inputs, vector storage, exact retrieval, default-off hybrid retrieval, and benchmark limits.
- [Deployment](docs/deployment.md): infrastructure, environments, migrations, and recovery.
- [Usage](docs/usage.md): setup, configuration, tests, and request examples.
- [Search benchmark](docs/search-baseline.md): method, results, and reproduction steps.

## Limitations

- Retrieval loads the full recipe set before ranking.
- Hybrid retrieval is off by default and not enabled in hosted environments. Its relevance evidence comes from a small synthetic fixture, and vector neighbors lower precision by filling the top results.
- Exclusions in a query, such as "no peanuts", are not enforced.
