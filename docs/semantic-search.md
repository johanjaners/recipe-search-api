# Semantic search

The API does not use semantic retrieval. This document describes the internal benchmark path for testing Azure OpenAI embeddings and exact pgvector retrieval without changing the default API search or ranking. See [architecture](architecture.md) for the request path and [search-baseline](search-baseline.md) for measured lexical and vector results.

## Stored embeddings

The benchmark uses `RecipeEmbeddingText` to derive stable inputs from persisted recipe names and raw ingredients, and to construct query inputs from preinterpreted translations and terms. It stores 1,536-dimensional vectors in `RecipeEmbeddings`, keyed by recipe ID with the embedding model identity and SHA-256 input hash. A changed input or model identity requires re-embedding; the cascading foreign key removes an embedding when its recipe is deleted. This keeps stored vectors tied to the canonical recipe row rather than caller-supplied copies.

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

## Backfill and exact retrieval

- Backfill sorts fixture input, loads canonical recipes from PostgreSQL, skips unchanged model/hash pairs, and commits batches transactionally. It locks and revalidates source rows at commit to reject concurrent edits or deletions.
- Limits are 2,016 recipe provider inputs per run including retries, batch size 64, concurrency 4, and one retry for transient failures. A 30-second backfill deadline and 20-second Azure request deadline bound work; SDK retries are disabled. Caller cancellation propagates, failed batch entities are detached before retry, and earlier committed batches remain.
- Exact retrieval orders by cosine distance and then recipe ID. There is no approximate-nearest-neighbor index. Zero, non-finite, wrong-dimension, and incompatible-model vectors fail explicitly.
- The default fixture provider creates deterministic synthetic hash vectors and makes no model calls. The optional Azure mode selects at most half of the input cap for recipe embeddings, reserving one retry per selected recipe; it requires all labeled recipes and adds one request for each of the 12 benchmark queries. No live embedding requests were made.

The benchmark prepares and validates all 12 query vectors before recipe backfill, so a failed query embedding does not incur recipe embedding cost. Those 12 query vectors are additional provider inputs beyond the recipe-input cap. Reports include both lexical and vector corpus sizes and flag differing populations; results from different populations are not directly comparable.

The live Azure mode requires owner approval for the deployment, model/version, access, and a hard usage/spend budget. It is gated by `--live-azure --confirm-live-model-spend --max-inputs <32..2016>` and requires `AZURE_OPENAI_ENDPOINT`, `AZURE_OPENAI_API_KEY`, `AZURE_OPENAI_EMBEDDING_DEPLOYMENT`, and `AZURE_OPENAI_EMBEDDING_MODEL_ID`. The model ID must include a version, and deployment identity must be independently confirmed. See [deployment migrations](deployment.md#migrations) for the vector schema's approval and extension boundary, and the [search baseline](search-baseline.md#rs-03b--exact-pgvector-reference) for synthetic measurements and their limits.
