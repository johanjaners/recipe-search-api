# Architecture

Recipe Search is an ASP.NET Core API for finding recipes from ingredient lists or multilingual free-text queries. When enabled, Azure OpenAI interprets free text; PostgreSQL supplies recipes through EF Core, and deterministic C# scoring ranks them. See the [README](../README.md), [usage](usage.md), [semantic-search notes](semantic-search.md), and [deployment guide](deployment.md).

## Design decision

**Requirement:** demonstrate Azure OpenAI interpretation of multilingual, free-form recipe queries while keeping retrieval and ranking explainable, bounded, and repeatable.

**Design:** three separate steps, each behind its own abstraction in the Application layer.

1. **Interpretation** (`IQueryInterpretationService`) uses Azure OpenAI to translate and normalize input into English ingredients and keywords. The anonymous API's explicit opt-in selects this AI path; the deterministic interpreter is the default and fallback.
2. **Retrieval** (`IRecipeRepository`) returns recipes from PostgreSQL.
3. **Ranking** (`IRecipeRankingService`) scores recipes with fixed rules in C#.

**Why separate them:**

- The model's non-deterministic output stays at the edge. Everything after it is a pure function of the interpreted query and the recipes, so ranking is unit-testable with fixed input.
- Each step can change on its own. Retrieval was compared with a PostgreSQL candidate filter without touching interpretation or scoring (see the [benchmark report](search-baseline.md)).
- If the shared quota is exhausted or unavailable, the chat-completion call fails or times out, response processing throws, or the deserialized response is null, interpretation falls back to request ingredients plus keywords split from the raw query. Caller cancellation propagates. Valid JSON with empty ingredient and keyword lists remains a valid AI result and does not trigger fallback.

## Component boundaries

The AI path crosses explicit ownership boundaries. The API owns HTTP policy, configuration and composition; the Application service orchestrates interfaces; Infrastructure owns the Azure OpenAI client and interpretation; API/Data implements the quota and recipe persistence adapters; PostgreSQL owns shared quota state and recipe data.

```mermaid
flowchart LR
    Client["Client"]
    subgraph Api["API boundary - RecipeSearch.Api"]
        Http["Forwarded-header policy<br/>request and per-instance rate limits"]
        Controller["RecipeController<br/>body and field validation"]
        Composition["DI, configuration<br/>startup EF migrations"]
        QuotaAdapter["PostgresAiAttemptQuota<br/>atomic reservation adapter"]
        DataSource["NpgsqlDataSource<br/>pooled direct SQL"]
        RecipeAdapter["EfRecipeRepository"]
        DbContext["RecipeDbContext"]
    end
    subgraph App["Application boundary"]
        Search["RecipeSearchService<br/>interpret, retrieve, rank"]
        InterpretationPort["IQueryInterpretationService"]
        RecipePort["IRecipeRepository"]
        Ranking["RecipeRankingService"]
    end
    subgraph Infra["AI infrastructure boundary"]
        AiInterpreter["AzureOpenAiQueryInterpretationService"]
        Chat["AzureChatClient<br/>15-second total deadline<br/>zero SDK retries"]
        EmbeddingAdapter["AzureOpenAiEmbeddingGenerator<br/>benchmark or hybrid opt-in"]
        QuotaEmbedding["QuotaGuardedEmbeddingGenerator<br/>hybrid query embeddings"]
        QuotaPort["IAiAttemptQuota"]
        Deterministic["DeterministicQueryInterpretationService"]
    end
    Database[("PostgreSQL<br/>AiAttemptQuotas + Recipes + RecipeEmbeddings")]
    Model["Azure OpenAI chat deployment"]
    EmbedModel["Azure OpenAI embedding deployment"]
    Benchmark["Internal benchmark harness"]

    Client --> Http --> Controller --> Search
    Search --> InterpretationPort
    Composition -. "AI opt-in selects" .-> AiInterpreter
    Composition -. "default selects" .-> Deterministic
    InterpretationPort -. "implemented by" .-> AiInterpreter
    InterpretationPort -. "implemented by" .-> Deterministic
    AiInterpreter --> Chat
    Chat --> QuotaPort
    QuotaPort -. "implemented by" .-> QuotaAdapter
    QuotaAdapter --> DataSource --> Database
    Chat --> Model
    Search --> RecipePort
    RecipePort -. "implemented by" .-> RecipeAdapter
    RecipeAdapter --> DbContext --> Database
    Composition --> DbContext
    Benchmark --> RecipeAdapter
    Benchmark -. "live mode only" .-> EmbeddingAdapter
    EmbeddingAdapter --> EmbedModel
    Search -. "hybrid opt-in" .-> VectorCandidates["FallbackRecipeVectorCandidateSearch<br/>exact cosine, lexical fallback"]
    VectorCandidates --> DbContext
    VectorCandidates --> QuotaEmbedding
    QuotaEmbedding --> QuotaPort
    QuotaEmbedding --> EmbeddingAdapter
    Search --> Ranking
    Search --> Controller
```

`IAiAttemptQuota` is declared in the Infrastructure AI boundary; `PostgresAiAttemptQuota` in API/Data implements it. This keeps the Azure client independent of Npgsql and the quota table. Dependency injection supplies the PostgreSQL adapter at runtime.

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

At startup the API applies EF migrations through `20261212121859_AddAiAttemptQuota`; the vector migration is separate. See [deployment and migrations](deployment.md#migrations).

## Layers

The solution is split into four source projects plus tests (`src/` and `tests/`).

### API (`RecipeSearch.Api`)

- Controller, request and response contracts, and request validation including bounded input. Blank ingredients are dropped and the language defaults to `en`.
- Dependency injection selects the AI interpreter only when `AzureOpenAI:AllowAnonymousInterpretation` is true; otherwise it selects deterministic interpretation. It registers hybrid vector candidates only when `AzureOpenAI:AllowAnonymousHybridRetrieval` is true. Swagger, trusted forwarding, and a per-client fixed-window rate limit also belong here.
- The EF Core `RecipeDbContext`, migrations, and `EfRecipeRepository`, which implements the Application's repository contract. `FallbackRecipeVectorCandidateSearch` implements the optional vector-candidate contract.

### Application (`RecipeSearch.Application`)

- Service contracts for interpretation, retrieval, optional vector candidates, ranking, and search.
- `RecipeSearchService` orchestrates interpret, retrieve, and rank. With vector candidates it applies `ReciprocalRankFusion`.
- `RecipeRankingService` holds the scoring rules.

### Domain (`RecipeSearch.Domain`)

Plain models: `Recipe`, `RecipeSearchQuery`, `InterpretedQuery`, and `RankedRecipeResult`.

### Infrastructure (`RecipeSearch.Infrastructure`)

The Azure OpenAI integration: `AzureChatClient`, `AzureOpenAiQueryInterpretationService`, and the `IAiAttemptQuota` port.

### Tests

- `tests/RecipeSearch.Tests` holds unit tests for the search service and the ranker, plus the baseline checks.
- `tests/RecipeSearch.Baseline` is the harness for the [lexical comparison](search-baseline.md) and [vector retrieval evaluation](semantic-search.md). It also holds the benchmark-only candidate-filter repository.

## Query interpretation

Azure OpenAI interpretation is the project's multilingual capability. `AzureOpenAiQueryInterpretationService` sends the request's ingredients, query text, and language to the configured chat deployment when `AzureOpenAI:AllowAnonymousInterpretation` is enabled. Before every model call, `AzureChatClient` reserves one attempt through `IAiAttemptQuota` (see [quota](#shared-postgresql-quota-and-concurrency)). It uses no automatic retries and one 15-second deadline covers both quota wait and model inference. The request asks for a JSON object at temperature 0.2 and at most 150 output tokens.

The prompt asks the model to:

- translate to normalized English,
- put concrete foods in `ingredients`,
- put only dish type, flavor, cuisine, method, dietary preference, or meal context in `keywords`,
- leave out filler words and generic cooking verbs.

The response is mapped to an `InterpretedQuery` (ingredients, keywords, translated query, detected language). Ingredients are de-duplicated, and keywords exclude anything already listed as an ingredient. Quota exhaustion, quota-store failure, model failure, timeout, malformed response, or a null result logs as appropriate and uses deterministic interpretation. Caller cancellation propagates. Recipe retrieval still requires PostgreSQL; deterministic interpretation does not hide a recipe-database failure.

## Shared PostgreSQL quota and concurrency

`AiAttemptQuotas` is a single-row counter (`Id = 1`) shared by all instances using the same database. Migration `20261212121859_AddAiAttemptQuota` creates it at startup.

| Column | Type | Meaning |
| --- | --- | --- |
| `Id` | `integer` primary key | Singleton key `1` |
| `UtcDay` | `date` | Day the counter applies to |
| `Attempts` | `integer` | Reservations committed that day |

```mermaid
sequenceDiagram
    participant Chat as AzureChatClient
    participant Store as PostgresAiAttemptQuota
    participant DB as PostgreSQL
    participant AI as Azure OpenAI
    Chat->>Store: TryAcquireAsync
    Store->>DB: BEGIN, insert row 1 if absent
    Store->>DB: SELECT row 1 FOR UPDATE
    Store->>DB: UPDATE day and attempts RETURNING Attempts
    Store->>DB: COMMIT, lock released
    Store-->>Chat: granted or exhausted
    opt granted
        Chat->>AI: Chat completion
    end
```

- The `UPDATE` resets the count on a new UTC day, otherwise increments while `Attempts < limit`. `GREATEST` stops a backwards clock from reopening a past day.
- A returned row means granted. No row means exhausted.
- The UTC day is read with `statement_timestamp()` after the lock is held, so a waiter crossing midnight counts toward the new day.
- The model is called only after commit. Failed, timed-out or cancelled calls keep their reservation, and there is no refund.

**Concurrency:** `FOR UPDATE` serializes the short reservation transactions across threads, processes and instances sharing the database. Limit check and increment are one atomic statement, and a test with 125 concurrent reservations over two connection pools grants exactly 100. No in-process lock is used. Model calls are not serialized because the lock is released before inference.

**Limits:**
- The quota is an attempt limit, not a monetary cap, and does not cover other consumers of the Azure resource.
- All instances must share the database and `AzureOpenAI:DailyAttemptLimit`.
- A quota-store error skips the model call and falls back to deterministic interpretation.
- The HTTP rate limiter is separate: in memory, per client IP, per instance. See [usage controls](usage.md#public-api-controls).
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

The application retrieves every recipe (`GetAllAsync`, ordered by ID) and ranks them in C#. A PostgreSQL candidate filter was compared with this path using the same ranker; it returned the same ordered results from fewer candidates, but combined latency was mixed, so it remains benchmark-only. See the [search baseline](search-baseline.md) for measurements and limits.

Exact pgvector retrieval is off in the HTTP request flow by default. When hybrid retrieval is enabled, it runs after lexical ranking, reserves the shared daily attempt quota for each query embedding, and returns lexical results on any failure. A live comparison on 24 synthetic recipes raised recall@5 from 14/17 to 17/17 but lowered precision. Embeddings, storage lifecycle, fusion, and fallback are documented in [semantic search](semantic-search.md#default-off-hybrid-retrieval).

## Current limitations

- Retrieval loads the full recipe set before ranking.
- The default API remains lexical and rule-based. Hybrid retrieval is measured only on a small synthetic fixture, fills results with vector neighbors, and has no production relevance claim.
- Exclusions in a query are not enforced.
- Azure OpenAI interpretation is opt-in for the unauthenticated runtime; deterministic interpretation is used when it is off or unavailable.
