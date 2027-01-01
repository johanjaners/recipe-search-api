# Deployment

This document covers the API's hosting dependencies, environment boundaries, database migrations, and recovery expectations. It does not claim that a proposed recovery target has been achieved.

## Infrastructure

```mermaid
flowchart LR
    GH["GitHub Actions (push to main)"] -->|publish and deploy| AS["Azure App Service"]
    U["Client or Swagger UI"] --> AS
    AS --> PG[("PostgreSQL")]
    AS -. "when AI opt-in is enabled" .-> AO["Azure OpenAI deployment"]
```

- **Azure App Service** hosts the API. A push to `main` builds, publishes, and deploys it with [`main_recipe-search-api.yml`](../.github/workflows/main_recipe-search-api.yml).
- **PostgreSQL** stores recipes and shared AI-attempt quota state. The API reads `ConnectionStrings:DefaultConnection` and fails startup if it is missing.
- **Azure OpenAI** chat interpretation requires `AzureOpenAI:Endpoint`, `AzureOpenAI:ApiKey`, and `AzureOpenAI:DeploymentName`. Anonymous use remains opt-in.
- **Hybrid retrieval** is off by default. Enabling `AzureOpenAI:AllowAnonymousHybridRetrieval` also requires `AzureOpenAI:EmbeddingDeploymentName` and `AzureOpenAI:EmbeddingModelId`, the approved vector migration, and stored embeddings from the same deployment; otherwise searches fall back to lexical results. No hosted environment enables it. See [semantic search](semantic-search.md#default-off-hybrid-retrieval).
- The internal live-embedding benchmark additionally requires `AZURE_OPENAI_EMBEDDING_DEPLOYMENT` and `AZURE_OPENAI_EMBEDDING_MODEL_ID`, explicit approval and CLI confirmation, and a loopback disposable database. It can reuse the API's local Azure user secrets and does not change hosting or migration requirements. See [semantic search](semantic-search.md#bounded-live-comparison).
- Pull requests to `main` run a Release build and test through [`pr-validation.yml`](../.github/workflows/pr-validation.yml).

## Environments

| Environment | Purpose and boundary |
| --- | --- |
| Local and pull-request checks | Use disposable PostgreSQL and synthetic fixtures for correctness, migration checks, and comparisons. Do not use production data for tests. |
| Development and preview | The separate development database is persistent and contains synthetic data; preview branches are not currently configured. For migration validation, use a temporary branch, set an expiration, and remove it after the check. |
| Production | Uses separate connection settings and a restricted runtime identity for application data access. Schema changes follow a reviewed release path; do not treat startup as approval to apply the vector schema. |

## Migrations

The API applies EF migrations during startup only through `20261212121859_AddAiAttemptQuota`. Startup creates the migration history table if needed, opens a transaction, and acquires the provider migration lock before reading migration history. If later migrations are already applied and the automatic boundary is present, startup returns without changing them; if a later migration exists but the boundary is absent, startup fails. This serializes startup instances with EF migrators and avoids a stale history read rolling back a concurrently applied migration. Extending the automatic boundary requires reviewing this behavior.

`20261219231448_AddRecipeEmbeddings` is separate from startup. It creates the `vector` extension if needed and adds the `RecipeEmbeddings` table without rewriting recipe rows; rollback removes that table but leaves the database-wide extension installed. Apply it only after owner approval, using a migration identity allowed to install the extension or a database where the owner preinstalled it. The API runtime identity does not need extension-creation rights.

On the hosted Neon PostgreSQL 18.7 databases (checked 2026-12-20), pgvector 0.8.7 is trusted. The inspected owner role applied the migration on a separate synthetic development database and verified `vector(1536)`, the cascading foreign key, exact cosine ordering, wrong-dimension rejection, and an idempotent re-run. Read-only checks showed the production owner role had `neon_superuser` membership, `CREATE` on the database and schema, and ownership of `Recipes` and the migration history table. A production vector migration has not been applied, and the application runtime identity was not inspected. On the disposable pgvector image, extension creation succeeded for the CI-style `recipe_test` superuser and failed for a non-superuser; the test identity is not a runtime-role recommendation. The CI workflow uses upstream `pgvector/pgvector:pg17`, pinned by digest. No live Azure embedding deployment was inspected or modified. See [semantic search](semantic-search.md) for the embedding data path and the [search baseline](search-baseline.md#rs-03b--exact-pgvector-reference) for measured results.

## Recovery

**Proposed development-drill targets, not verified capabilities or production commitments:** at most five minutes of lost writes (RPO) and 30 minutes to restore successful search (RTO). Measure both before making any production claim.

For a synthetic development drill, first verify the database's restore history covers the target. Write timestamped markers, simulate a bad change, restore a new branch at a known-good point, and validate data, schema, and search before switching the staging API connection. Record elapsed recovery time, the last recovered marker, and cutover and rollback steps. Use the results to decide whether production needs a separate backup or cross-region recovery plan.
