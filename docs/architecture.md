# Architecture

Recipe Search turns an ingredient list or a free-text query into ranked recipes. Optional Azure OpenAI interpretation supports multilingual input; deterministic interpretation is the default. PostgreSQL supplies recipes through EF Core, and a deterministic C# ranker orders them. See the [README](../README.md) for the overview and [usage](usage.md) for setup and requests.

## Design decision

**Requirement:** accept multilingual, free-form input while keeping the ranking of recipes explainable and repeatable.

**Design:** three separate steps, each behind its own abstraction in the Application layer.

1. **Interpretation** (`IQueryInterpretationService`) optionally uses AI to normalize input into English ingredients and keywords; the default is deterministic.
2. **Retrieval** (`IRecipeRepository`) returns recipes from PostgreSQL.
3. **Ranking** (`IRecipeRankingService`) scores recipes with fixed rules in C#.

**Why separate them:**

- The model's non-deterministic output stays at the edge. Everything after it is a pure function of the interpreted query and the recipes, so ranking is unit-testable with fixed input.
- Each step can change on its own. Retrieval was compared with a PostgreSQL candidate filter without touching interpretation or scoring (see the [benchmark report](search-baseline.md)).
- If the chat-completion call or response processing throws, or the deserialized response is null, interpretation falls back to the request's ingredients plus keywords split from the raw query. Valid JSON with empty ingredient and keyword lists does not trigger this fallback.

## Request flow

```mermaid
sequenceDiagram
    participant C as Client
    participant A as API (RecipeController)
    participant S as RecipeSearchService
    participant I as Query interpretation
    participant O as Azure OpenAI
    participant R as EfRecipeRepository
    participant P as PostgreSQL
    participant K as RecipeRankingService

    C->>A: POST /api/Recipe/search
    A->>A: Validate and normalize request
    A->>S: SearchAsync(query)
    S->>I: InterpretAsync(query)
    alt AI enabled and quota available
        I->>P: Reserve one daily attempt
        I->>O: Chat completion (JSON)
        O-->>I: ingredients, keywords, translation
    else AI disabled or unavailable
        I->>I: Deterministic interpretation
    end
    I-->>S: InterpretedQuery
    S->>R: GetAllAsync()
    R->>P: Select all recipes (EF Core)
    P-->>R: Recipes
    R-->>S: Recipes
    S->>K: Rank(recipes, query, top)
    K-->>S: Top N results with scores
    S-->>A: Query and results
    A-->>C: 200 with normalized terms and results
```

At startup the API applies pending EF Core migrations before serving requests.

## Layers

The solution is split into four source projects plus tests (`src/` and `tests/`).

### API (`RecipeSearch.Api`)

- Controller, request and response contracts, and request validation including bounded input. Blank ingredients are dropped and the language defaults to `en`.
- Dependency injection, Swagger, a per-client fixed-window rate limit, and a PostgreSQL-backed shared AI attempt quota.
- The EF Core `RecipeDbContext`, migrations, and `EfRecipeRepository`, which implements the Application's repository contract.

### Application (`RecipeSearch.Application`)

- Service contracts for interpretation, retrieval, ranking, and search.
- `RecipeSearchService` orchestrates interpret, retrieve, and rank.
- `RecipeRankingService` holds the scoring rules.

### Domain (`RecipeSearch.Domain`)

Plain models: `Recipe`, `RecipeSearchQuery`, `InterpretedQuery`, and `RankedRecipeResult`.

### Infrastructure (`RecipeSearch.Infrastructure`)

The Azure OpenAI integration: `AzureChatClient` and `AzureOpenAiQueryInterpretationService`.

### Tests

- `tests/RecipeSearch.Tests` holds unit tests for the search service and the ranker, plus the baseline checks.
- `tests/RecipeSearch.Baseline` is the benchmark harness for the [search comparison](search-baseline.md). It also holds the benchmark-only candidate-filter repository.

## Query interpretation

When explicitly enabled, `AzureOpenAiQueryInterpretationService` sends the request's ingredients, query text, and language to the chat deployment. Before sending, the client atomically reserves one of at most 100 UTC-day attempts across instances sharing the PostgreSQL store. It uses no automatic retries and has a 15-second total deadline. The client requests a JSON object at temperature 0.2 with at most 150 output tokens. Exhausted quota, store failure, model failure or timeout causes deterministic interpretation. See [usage controls](usage.md#public-api-controls) for limits and deployment assumptions.

The prompt asks the model to:

- translate to normalized English,
- put concrete foods in `ingredients`,
- put only dish type, flavor, cuisine, method, dietary preference, or meal context in `keywords`,
- leave out filler words and generic cooking verbs.

The response is mapped to an `InterpretedQuery` (ingredients, keywords, translated query, detected language). Ingredients are de-duplicated, and keywords exclude anything already listed as an ingredient. On any error, or a null result, the fallback described above is used.

## Scoring rules

`RecipeRankingService` scores every recipe it receives, drops scores of 0, sorts by score descending, and takes the top N. Ties keep the input order, which the repository sets by recipe ID.

For each interpreted **ingredient**, the best match across the recipe's parsed ingredient lines counts once:

| Points | Match |
| --- | --- |
| +6 | Ingredient line equals the term |
| +4 | Line contains the term, or contains every word of the term |
| +1 | Line contains at least one word of the term |

Plus +2 if the ingredient appears in the recipe name.

For each interpreted **keyword**:

| Points | Match |
| --- | --- |
| +3 | Recipe name contains the keyword |
| +2 | Otherwise, the raw ingredients text contains it |

Matching is case-insensitive substring matching. The score is the sum of all matches. Ranking has no exclusion rules: a query such as "no peanuts" does not filter recipes out.

## Retrieval

The application retrieves every recipe (`GetAllAsync`, ordered by ID) and ranks them in C#. A PostgreSQL candidate filter was compared with this path in a benchmark that kept the same ranker. It returned the same ranked results from far fewer candidates, but combined latency was mixed on the synthetic data, so it stays benchmark-only. See the [benchmark report](search-baseline.md) for the workload, timings, and limits.

## Deployment dependencies

```mermaid
flowchart LR
    GH["GitHub Actions (push to main)"] -->|publish and deploy| AS["Azure App Service"]
    U["Client or Swagger UI"] --> AS
    AS --> PG[("PostgreSQL")]
    AS --> AO["Azure OpenAI deployment"]
```

- **Azure App Service** hosts the API. A push to `main` builds, publishes, and deploys it with the workflow in `.github/workflows/main_recipe-search-api.yml`.
- **PostgreSQL** stores recipes. The connection string is read from `ConnectionStrings:DefaultConnection`, and startup fails if it is missing.
- **Azure OpenAI** needs `AzureOpenAI:Endpoint`, `AzureOpenAI:ApiKey`, and `AzureOpenAI:DeploymentName`.

Pull requests to `main` run a Release build and test through `.github/workflows/pr-validation.yml`.

## Current limitations

- Retrieval loads the full recipe set before ranking.
- Ranking is rule-based; there is no semantic search.
- Exclusions in a query are not enforced.
- Multilingual AI interpretation requires an opt-in and falls back to simple deterministic interpretation when unavailable.

Proposed next steps, not implemented: recipe embeddings with pgvector, semantic retrieval combined with rule-based filtering, and evaluating candidate filtering and indexing on a representative workload.
