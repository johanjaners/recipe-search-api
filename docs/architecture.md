# Architecture

Recipe Search is an AI-powered multilingual recipe-search API and portfolio project. Azure OpenAI interprets free-text input as normalized recipe ingredients and keywords; PostgreSQL supplies recipes through EF Core, and a deterministic C# ranker produces explainable results. The public, unauthenticated runtime keeps model calls disabled by default and requires an explicit safety opt-in. This is a usage-safety setting; Azure OpenAI remains the project's defining AI feature. See the [README](../README.md) for the overview and [usage](usage.md) for setup and requests.

## Design decision

**Requirement:** demonstrate Azure OpenAI interpretation of multilingual, free-form recipe queries while keeping retrieval and ranking explainable, bounded, and repeatable.

**Design:** three separate steps, each behind its own abstraction in the Application layer.

1. **Interpretation** (`IQueryInterpretationService`) uses Azure OpenAI to translate and normalize input into English ingredients and keywords. The anonymous API's explicit opt-in selects this AI path; the deterministic interpreter supplies the safe default and fallback.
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
        QuotaPort["IAiAttemptQuota"]
        Deterministic["DeterministicQueryInterpretationService"]
    end
    Database[("PostgreSQL<br/>AiAttemptQuotas + Recipes")]
    Model["Azure OpenAI deployment"]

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
    Search --> Ranking
    Search --> Controller
```

`IAiAttemptQuota` is declared in the Infrastructure AI boundary; `PostgresAiAttemptQuota` in API/Data implements it. This keeps the Azure client independent of Npgsql and the quota table. Dependency injection supplies the PostgreSQL adapter at runtime.

## Request and AI quota flow

```mermaid
sequenceDiagram
    participant C as Client
    participant Edge as API middleware/controller
    participant S as Application RecipeSearchService
    participant I as Query interpretation
    participant Chat as Infrastructure AzureChatClient
    participant Port as IAiAttemptQuota
    participant Store as API/Data PostgresAiAttemptQuota
    participant DB as Shared PostgreSQL
    participant Model as Azure OpenAI
    participant R as EF recipe repository
    participant Rank as Deterministic C# ranker

    C->>Edge: POST /api/Recipe/search
    Edge->>Edge: Trust configured proxies, apply 5/min per-instance IP limit
    Edge->>Edge: Enforce 16 KiB body and field limits
    Edge->>S: SearchAsync(validated query)
    S->>I: InterpretAsync(query)
    alt Anonymous AI opt-in is off
        I->>I: Deterministically split input terms
    else AI opt-in is on
        I->>Chat: GetCompletionAsync(prompt, cancellation)
        Note over Chat,Store: One 15-second deadline covers quota wait and inference
        Chat->>Port: TryAcquireAsync(deadline token)
        Port->>Store: TryAcquireAsync via DI-bound adapter
        Store->>DB: BEGIN
        Store->>DB: INSERT logical row id=1 if absent (attempts=0)
        Store->>DB: SELECT row id=1 FOR UPDATE
        Store->>DB: Conditional UPDATE: UTC day + attempt count, RETURNING
        Note over Store,DB: statement_timestamp() is sampled after the row lock
        alt RETURNING row received - reservation granted
            Store->>DB: COMMIT reservation
            Store-->>Port: true
            Port-->>Chat: grant
            Chat->>Model: One chat completion; max 150 output tokens
            Note over Chat,Model: SDK retries disabled; database transaction is already closed
            alt Model completion succeeds
                Model-->>Chat: JSON query interpretation
                Chat-->>I: Completion text
                I->>I: Deserialize and normalize terms
                alt Valid result, including empty term lists
                    Note over I: Continue with normalized result
                else Malformed response, processing error, or null result
                    I->>I: Log and deterministically interpret
                end
            else Model failure or internal timeout
                Model-->>Chat: Error or deadline timeout
                Chat-->>I: Exception
                I->>I: Log and deterministically interpret
            end
        else No RETURNING row - daily quota exhausted
            Store->>DB: COMMIT without increment
            Store-->>Port: false
            Port-->>Chat: deny
            Chat-->>I: Quota-exhausted signal
            I->>I: Log and deterministically interpret
        else Quota-store failure or internal timeout
            Store-->>Port: Exception
            Port-->>Chat: Exception
            Chat-->>I: Exception
            I->>I: Log and deterministically interpret
        end
    end
    Note over I,Chat: Store/model errors log and fall back; caller cancellation propagates
    I-->>S: InterpretedQuery
    S->>R: GetAllAsync()
    R->>DB: SELECT recipes through EF Core
    DB-->>R: Recipes ordered by ID
    R-->>S: Recipes
    S->>Rank: Rank(recipes, interpreted query, top)
    Rank-->>S: Top N ranked results
    S-->>Edge: Query and results
    Edge-->>C: 200 with normalized terms and results
```

At startup the API applies pending EF Core migrations before serving requests. The quota migration creates `AiAttemptQuotas` before the API accepts traffic.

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

Azure OpenAI query interpretation is the project's core AI capability. `AzureOpenAiQueryInterpretationService` sends the request's ingredients, query text, and language to the configured chat deployment. The explicit `AzureOpenAI:AllowAnonymousInterpretation` switch protects the unauthenticated API by keeping that path off by default; it does not change the architecture's purpose. Before every model call, `AzureChatClient` reserves one of at most 100 attempts per UTC day through `IAiAttemptQuota`. It uses no automatic retries and one 15-second deadline covers both quota wait and model inference. The request asks for a JSON object at temperature 0.2 and at most 150 output tokens.

The prompt asks the model to:

- translate to normalized English,
- put concrete foods in `ingredients`,
- put only dish type, flavor, cuisine, method, dietary preference, or meal context in `keywords`,
- leave out filler words and generic cooking verbs.

The response is mapped to an `InterpretedQuery` (ingredients, keywords, translated query, detected language). Ingredients are de-duplicated, and keywords exclude anything already listed as an ingredient. Quota exhaustion, quota-store failure, model failure, timeout, malformed response, or a null result logs as appropriate and uses deterministic interpretation. Caller cancellation propagates. Recipe retrieval still requires PostgreSQL; deterministic interpretation does not hide a recipe-database failure.

## Shared PostgreSQL quota and concurrency

`AiAttemptQuotas` is a one-row logical counter shared by every updated application instance using the same PostgreSQL database:

| Column | Type | Meaning |
| --- | --- | --- |
| `Id` | `integer` primary key | The adapter uses the singleton key `1`. |
| `UtcDay` | `date` | UTC day to which the current counter applies. |
| `Attempts` | `integer` | Number of committed reservations for that UTC day. |

`20261212121859_AddAiAttemptQuota` creates this table. At API startup, `Database.MigrateAsync()` applies pending migrations before the application starts serving requests.

For each prospective Azure OpenAI call, `PostgresAiAttemptQuota.TryAcquireAsync` opens a database transaction and:

1. Inserts logical row `Id = 1` with today's UTC date and zero attempts if it does not exist (`ON CONFLICT DO NOTHING`).
2. Selects that row `FOR UPDATE`, acquiring PostgreSQL's row-level lock. Concurrent reservations, including those from other API processes, wait on the same row.
3. In a separate statement after acquiring the lock, reads `statement_timestamp()` as the current UTC date. It conditionally updates the row: move the day forward and reset attempts to one for a newer UTC day; otherwise increment by one only while `Attempts < @limit`. `GREATEST` prevents a backwards-moving clock from reopening an earlier daily window.
4. Uses `UPDATE ... RETURNING Attempts` as the grant decision. A returned row means reserved; no returned row means exhausted. It commits either result and releases the lock before returning to `AzureChatClient`.
5. Only after a successful reservation commit does `AzureChatClient` send one completion request. If the reservation fails, it sends no model request.

**Concurrency guarantee.** The PostgreSQL primary key identifies the shared row, and `SELECT ... FOR UPDATE` serializes the short reservation transactions across request threads, processes, and instances that share this database. The conditional update and returned row make limit-check plus increment one atomic decision; 125 simultaneous test reservations across two independent connection pools granted exactly 100. No process-local mutex is relied on for the aggregate quota. The transaction ends before network inference, so it does not serialize model calls; calls that each received a reservation may execute concurrently.

The quota is global to that database, not per user or Azure resource. Every instance must share the same database and `AzureOpenAI:DailyAttemptLimit`; mismatched settings can violate a lower intended limit. A committed reservation remains spent if inference subsequently fails, times out, or the caller cancels. Cancellation during reservation prevents a late grant from starting inference. If cancellation races with the database commit, the caller may not learn whether PostgreSQL committed; the application sends no compensating decrement. A reservation's day is selected when its update runs after lock acquisition, so a waiter crossing midnight is charged to the new UTC day. A quota-store exception prevents the model call and triggers deterministic interpretation. These are attempt controls, not a monetary cap; other deployments and Azure resource consumers are outside this counter. The separate HTTP request limiter remains in memory and applies per client IP per instance. See [usage controls](usage.md#public-api-controls) for configuration and limits.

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
    AS -. "when AI opt-in is enabled" .-> AO["Azure OpenAI deployment"]
```

- **Azure App Service** hosts the API. A push to `main` builds, publishes, and deploys it with the workflow in `.github/workflows/main_recipe-search-api.yml`.
- **PostgreSQL** stores recipes. The connection string is read from `ConnectionStrings:DefaultConnection`, and startup fails if it is missing.
- **Azure OpenAI** needs `AzureOpenAI:Endpoint`, `AzureOpenAI:ApiKey`, and `AzureOpenAI:DeploymentName`.

Pull requests to `main` run a Release build and test through `.github/workflows/pr-validation.yml`.

## Current limitations

- Retrieval loads the full recipe set before ranking.
- Ranking is rule-based; there is no semantic search.
- Exclusions in a query are not enforced.
- Azure OpenAI is the core multilingual interpretation capability; the unauthenticated runtime requires an explicit opt-in and uses deterministic interpretation when the guard is off or AI is unavailable.

Proposed next steps, not implemented: recipe embeddings with pgvector, semantic retrieval combined with rule-based filtering, and evaluating candidate filtering and indexing on a representative workload.
