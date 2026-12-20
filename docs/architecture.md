# Architecture

Recipe Search is a multilingual recipe-search API and portfolio project. Azure OpenAI can interpret free-text input as normalized recipe ingredients and keywords; PostgreSQL supplies recipes through EF Core, and a deterministic C# ranker produces explainable results. An exact pgvector path is available only through the internal benchmark harness. Model calls are off by default for the unauthenticated runtime. See the [README](../README.md) for the overview and [usage](usage.md) for setup and requests.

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
        EmbeddingAdapter["AzureOpenAiEmbeddingGenerator<br/>benchmark opt-in"]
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

At startup the API applies pending EF Core migrations before serving requests.

## Layers

The solution is split into four source projects plus tests (`src/` and `tests/`).

### API (`RecipeSearch.Api`)

- Controller, request and response contracts, and request validation including bounded input. Blank ingredients are dropped and the language defaults to `en`.
- Dependency injection selects the AI interpreter only when `AzureOpenAI:AllowAnonymousInterpretation` is true; otherwise it selects deterministic interpretation. Swagger, trusted forwarding, and a per-client fixed-window rate limit also belong here.
- The EF Core `RecipeDbContext`, migrations, and `EfRecipeRepository`, which implements the Application's repository contract.

### Application (`RecipeSearch.Application`)

- Service contracts for interpretation, retrieval, ranking, and search.
- `RecipeSearchService` orchestrates interpret, retrieve, and rank.
- `RecipeRankingService` holds the scoring rules.

### Domain (`RecipeSearch.Domain`)

Plain models: `Recipe`, `RecipeSearchQuery`, `InterpretedQuery`, and `RankedRecipeResult`.

### Infrastructure (`RecipeSearch.Infrastructure`)

The Azure OpenAI integration: `AzureChatClient`, `AzureOpenAiQueryInterpretationService`, and the `IAiAttemptQuota` port.

### Tests

- `tests/RecipeSearch.Tests` holds unit tests for the search service and the ranker, plus the baseline checks.
- `tests/RecipeSearch.Baseline` is the benchmark harness for the [search comparison](search-baseline.md). It also holds the benchmark-only candidate-filter repository.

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

The application retrieves every recipe (`GetAllAsync`, ordered by ID) and ranks them in C#. A PostgreSQL candidate filter was compared with this path in a benchmark that kept the same ranker. It returned the same ranked results from far fewer candidates, but combined latency was mixed on the synthetic data, so it stays benchmark-only. See the [benchmark report](search-baseline.md) for the workload, timings, and limits.

## RS-03B exact vector reference

**Scope**
- Default API search, ranking, contracts, interpretation, and safety controls are unchanged.
- Exact cosine retrieval is internal to the benchmark; it adds no HTTP route and makes no startup model calls.

**Compatibility and stored data**
- Azure adapter reuses `Azure.AI.OpenAI` 2.1.0. EF uses `Pgvector.EntityFrameworkCore` 0.3.0 with Npgsql EF Core 10.0.4; restore resolved Npgsql 10.0.4.
- Azure deployment and model/version identity are explicit. The adapter accepts `text-embedding-3-small:<version>` or `text-embedding-3-large:<version>` and requests 1,536 dimensions. Deployment identity is supplied by the operator and cannot be verified without a live call.
- Shared text formatting feeds 1,536-float vectors from persisted recipe rows, not caller-supplied copies. `RecipeEmbeddings` stores each vector with its model identity and SHA-256 input hash; changed text or model identity requires re-embedding. Before committing a generated batch, the backfill locks and revalidates its recipe rows so concurrent edits cannot leave stale vectors.
- The embedding table uses `RecipeId` as its primary key and a cascading recipe foreign key. Migration does not rewrite existing recipe rows.

```mermaid
flowchart LR
    Fixture["Synthetic recipe fixture"] --> RecipeText["RecipeEmbeddingText.ForRecipe<br/>name + raw ingredients"]
    RecipeText --> Backfill["Bounded backfill<br/>2,016 input cap"]
    Query["Preinterpreted benchmark query"] --> QueryText["RecipeEmbeddingText.ForQuery<br/>translation + terms"]
    Backfill --> Provider{"IRecipeEmbeddingGenerator"}
    QueryText --> Provider
    Provider --> Fake["SyntheticHashEmbeddingGenerator<br/>default; no model call"]
    Provider -. "explicit --live-azure only" .-> Adapter["AzureOpenAiEmbeddingGenerator<br/>20 s; zero SDK retries"]
    Adapter --> Azure["Azure OpenAI embedding deployment"]
    Fake --> ValidateRecipe["Validate recipe vector<br/>1,536 dimensions; finite; non-zero"]
    Adapter --> ValidateRecipe
    Fake --> ValidateQuery["Validate query vector<br/>1,536 dimensions; finite; non-zero"]
    Adapter --> ValidateQuery
    ValidateRecipe --> Store[("RecipeEmbeddings<br/>vector + model ID + input hash")]
    ValidateQuery --> Exact["Exact cosine scan<br/>distance, then RecipeId"]
    Store --> Exact
    Exact --> Report["Top 5 IDs + distances"]
```

**Backfill and retrieval**
- Backfill sorts fixture input, loads canonical recipes from PostgreSQL, skips unchanged model/hash pairs, and commits batches transactionally. It locks and verifies source rows at commit to reject concurrent edits or deletions. Limits: 2,016 recipe provider inputs per run including retries, batch size 64, concurrency 4, one retry for transient failures.
- Caller cancellation propagates. Each backfill request has a 30-second deadline; Azure requests have a 20-second deadline and SDK retries are disabled. Provider timeouts and transient errors receive at most one retry within the input budget. Failed batch entities are detached so persisted state can be reread on retry; prior committed batches remain.
- Exact retrieval orders by cosine distance, then recipe ID; it has no ANN index. Zero, non-finite, wrong-dimension, and incompatible-model vectors fail explicitly.
- The live Azure option reserves one retry per selected recipe, requires all labeled recipes, and additionally makes one embedding request for each of the 12 benchmark queries. No live-model requests were made. Do not run it until the owner approves deployment, model/version, access, and a hard usage/spend budget.

**Migration and CI**
- Migration `20261219231448_AddRecipeEmbeddings` creates the `vector` extension if needed and adds a separate table. Rollback drops only that table, leaving the database-wide extension installed.
- Startup creates the EF history table if needed, begins a transaction, and acquires the provider migration lock before reading migration history. It migrates only through `20261212121859_AddAiAttemptQuota`, never applies or rolls back the vector migration, and refuses to run if later migrations exist without that boundary. This serializes startup instances with EF migrators and prevents a stale history read from rolling back a concurrently applied vector migration. Adding later automatic migrations requires revisiting this explicit boundary. The vector migration must be applied separately after owner approval, using an identity with permission to install the extension or after owner preinstallation. On the hosted Neon PostgreSQL 18.7 databases (2026-12-20), pgvector 0.8.7 is a trusted extension. The inspected database owner role (a `neon_superuser` member) can apply the migration: it did so on a separate synthetic development database, and read-only checks show the same rights in production. Production still lacks the vector migration. The application runtime identity was not inspected, and startup does not need these rights.
- PR CI reuses upstream `pgvector/pgvector:pg17`, pinned by digest. Its disposable `recipe_test` superuser is test-only, not a runtime-role recommendation. See the [search report](search-baseline.md) for measurements and verification detail.

## Deployment dependencies

```mermaid
flowchart LR
    GH["GitHub Actions (push to main)"] -->|publish and deploy| AS["Azure App Service"]
    U["Client or Swagger UI"] --> AS
    AS --> PG[("PostgreSQL")]
    AS -. "when AI opt-in is enabled" .-> AO["Azure OpenAI deployment"]
```

- **Azure App Service** hosts the API. A push to `main` builds, publishes, and deploys it with the workflow in `.github/workflows/main_recipe-search-api.yml`.
- **PostgreSQL** stores recipes. The connection string is read from `ConnectionStrings:DefaultConnection`, and startup fails if it is missing.
- **Azure OpenAI** needs `AzureOpenAI:Endpoint`, `AzureOpenAI:ApiKey`, and `AzureOpenAI:DeploymentName`.
- The internal live-embedding benchmark additionally requires `AZURE_OPENAI_EMBEDDING_DEPLOYMENT` and `AZURE_OPENAI_EMBEDDING_MODEL_ID`; it requires an explicit confirmation flag and is restricted to a loopback disposable database.

Pull requests to `main` run a Release build and test through `.github/workflows/pr-validation.yml`.

## Current limitations

- Retrieval loads the full recipe set before ranking.
- The default API remains lexical and rule-based; the exact vector path is benchmark-only and has no production relevance claim.
- Exclusions in a query are not enforced.
- Azure OpenAI interpretation is opt-in for the unauthenticated runtime; deterministic interpretation is used when it is off or unavailable.

Proposed next steps, not implemented: run an approved Azure embedding evaluation, then consider hybrid retrieval or indexing only from measured evidence.
