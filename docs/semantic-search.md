# Semantic search

Search stays lexical and deterministic by default. An owner can enable hybrid retrieval, which fuses lexical ranking with Azure OpenAI embeddings and exact pgvector retrieval through reciprocal rank fusion (RRF); any failure returns the lexical result. This document describes that path and the benchmark that justified it. See [architecture](architecture.md) for the request path and [search-baseline](search-baseline.md) for the benchmark evidence.

## Stored embeddings

The benchmark and hybrid retrieval use `RecipeEmbeddingText` to derive stable inputs from persisted recipe names and raw ingredients, and to construct query inputs from interpreted translations and terms. It stores 1,536-dimensional vectors in `RecipeEmbeddings`, keyed by recipe ID with the embedding model identity and SHA-256 input hash. A changed input or model identity requires re-embedding; the cascading foreign key removes an embedding when its recipe is deleted. This keeps stored vectors tied to the canonical recipe row rather than caller-supplied copies.

The Azure adapter reuses `Azure.AI.OpenAI` 2.1.0. `Pgvector.EntityFrameworkCore` 0.3.0 restored with EF Core 10.0.15 and the repository's Npgsql EF Core provider 10.0.4. The embedding model ID must identify `text-embedding-3-small:<version>` or `text-embedding-3-large:<version>`; deployment identity is operator-supplied and cannot be verified without a live call. An injectable offline transport lets adapter tests cover request dimensions, response parsing, timeout, cancellation, and transient errors without live Azure calls.

## Embedding and retrieval flow

```mermaid
flowchart LR
    Fixture["Synthetic recipe fixture"] --> RecipeText["RecipeEmbeddingText.ForRecipe<br/>name + raw ingredients"]
    RecipeText --> Backfill["Bounded backfill<br/>2,016 input cap"]
    Query["Preinterpreted benchmark query"] --> QueryText["RecipeEmbeddingText.ForQuery<br/>translation + terms"]
    Backfill --> Provider{"IRecipeEmbeddingGenerator"}
    QueryText --> Provider
    Provider --> Fake["SyntheticHashEmbeddingGenerator<br/>default; no model call"]
    Provider -. "approved, paced comparison only" .-> Adapter["AzureOpenAiEmbeddingGenerator<br/>20 s; zero SDK retries"]
    Adapter --> Azure["Azure OpenAI embedding deployment"]
    Fake --> ValidateRecipe["Validate recipe vector<br/>1,536 dimensions; finite; non-zero"]
    Adapter --> ValidateRecipe
    Fake --> ValidateQuery["Validate query vector<br/>1,536 dimensions; finite; non-zero"]
    Adapter --> ValidateQuery
    ValidateRecipe --> Store[("RecipeEmbeddings<br/>vector + model ID + input hash")]
    ValidateQuery --> Exact["Exact cosine scan<br/>distance, then RecipeId"]
    Store --> Exact
    Exact --> Report["Top 5 IDs + distances"]
    Report --> RRF["RRF<br/>top 5 from each path"]
    Lexical["Lexical ranker<br/>same recipe corpus"] --> RRF
```

## Backfill and exact retrieval

- Backfill sorts fixture input, loads canonical recipes from PostgreSQL, skips unchanged model/hash pairs, and commits batches transactionally. It locks and revalidates source rows at commit to reject concurrent edits or deletions.
- Generic backfill limits are 2,016 recipe provider inputs per run including retries, batch size 64, concurrency 4, and one retry for transient failures. Backfill has a 30-second deadline **per attempt**, including any pacing wait, and the Azure request itself has a 20-second deadline; SDK retries are disabled. Caller cancellation propagates, failed batch entities are detached, and earlier committed batches remain until the benchmark connection closes.
- Exact retrieval orders by cosine distance and then recipe ID. There is no approximate-nearest-neighbor index. Zero, non-finite, wrong-dimension, and incompatible-model vectors fail explicitly.
- The default fixture provider creates deterministic synthetic hash vectors and makes no model calls. `--compare-semantic` uses the same reduced corpus and reports fusion, still without model calls.

## Bounded live comparison

Run the approved comparison with `--compare-semantic --live-azure --confirm-live-model-spend`. Both paths use the same 24 recipes: the 16 labeled-fixture recipes and the first eight synthetic distractors. The benchmark validates the fixture and generates all 12 query vectors before submitting any recipe inputs. It aborts rather than comparing incomplete populations.

- **Budget:** 36 requests without failures; at most 60 including one retry per recipe and no retries for queries. Each input is at most 128 UTF-8 bytes, for at most 7,680 input tokens by a conservative byte upper bound. This is not billed usage or a provider spending cap.
- **Pacing:** requests are sequential, with at least 1.25 seconds between starts, and the embedding phase stops after three minutes. Confirm that the deployment can accommodate this pacing alongside other traffic; the benchmark cannot reserve capacity or prevent overlapping usage elsewhere.
- **Configuration:** set `AZURE_OPENAI_EMBEDDING_DEPLOYMENT` and versioned `AZURE_OPENAI_EMBEDDING_MODEL_ID`. The benchmark can reuse the existing API `AzureOpenAI:Endpoint` and `AzureOpenAI:ApiKey` local user secrets. The `AZURE_OPENAI_ENDPOINT` and `AZURE_OPENAI_API_KEY` process variables can override them only as a pair. Confirm the configured resource and deployment before the run, and never copy or print the key.
- **Isolation:** use a disposable loopback database with pgvector preinstalled. Both recipe and vector tables are connection-local. This benchmark does not enter through the HTTP API or debit its shared daily attempt quota; its limits are local to the benchmark process.

RRF sums `1/(60 + rank)` for each distinct recipe across the two ranked lists. Missing recipes contribute zero; ties use ordinal recipe ID. RRF compares rankings without treating lexical scores and cosine distances as interchangeable. It is not a hard-exclusion filter. The benchmark fuses the top five from each path. See the [search baseline](search-baseline.md#live-azure-comparison) for the measured result and [deployment migrations](deployment.md#migrations) for the existing schema boundary.

## Default-off hybrid retrieval

The live comparison met the predeclared gate, so `RecipeSearchService` can fuse lexical and vector candidates. It is off unless `AzureOpenAI:AllowAnonymousHybridRetrieval` is `true`, because the API is anonymous and each query embedding is a paid model call.

```mermaid
flowchart LR
    Request["POST /api/Recipe/search"] --> Lexical["Interpret + lexical rank<br/>unchanged"]
    Lexical --> Enabled{"Hybrid enabled?"}
    Enabled -- "no (default)" --> Response["Response"]
    Enabled -- "yes" --> Stored{"Compatible stored vectors?"}
    Stored -- "no table, none, or mismatch" --> Response
    Stored -- "yes" --> Quota{"Reserve shared<br/>daily attempt"}
    Quota -- "exhausted or unavailable" --> Response
    Quota -- "reserved" --> Embed["Embed query<br/>no retries"]
    Embed -- "error" --> Response
    Embed --> Exact["Exact cosine top min(Top, 5)"]
    Exact --> RRF["RRF with lexical top Top"]
    RRF --> Response
```

- **Enablement:** set `AzureOpenAI:AllowAnonymousHybridRetrieval=true`, plus `AzureOpenAI:Endpoint`, `AzureOpenAI:ApiKey`, `AzureOpenAI:EmbeddingDeploymentName`, and versioned `AzureOpenAI:EmbeddingModelId`. Missing or unsupported settings stop startup. The stored vectors must have been created with the same deployment and model identity.
- **Quota:** each query embedding attempt reserves one attempt from the same PostgreSQL daily quota as AI interpretation (`AzureOpenAI:DailyAttemptLimit`) before the provider is called. One search with both features enabled can use two attempts.
- **Fallback:** a missing `RecipeEmbeddings` table, no compatible vectors, quota exhaustion or unavailability, provider errors, invalid vectors, and a 5-second deadline for the whole vector phase all return the lexical results. The vector phase runs after lexical ranking; a log warning records only the exception type. Caller cancellation still cancels the request.
- **Contract:** the request and response shapes are unchanged. RRF sets the order from the lexical top-N and the vector candidates. `score` keeps its lexical meaning: a vector candidate outside the lexical top-N reports its lexical score, which is `0` only when it has no lexical match. Scoring these candidates does not add them to the lexical list that RRF ranks.
- **Limits:** exact retrieval scans every stored vector, with no approximate index. Vector neighbors fill up to five slots even when they are not relevant, and exclusions are not enforced. Production has not applied the vector migration or backfilled embeddings, so enabling the option there would fall back on every request.
