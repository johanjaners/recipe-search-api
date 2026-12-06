# Recipe Search API

ASP.NET Core Web API for recipe search using ingredients and natural language queries.

The API supports deterministic recipe ranking and Azure OpenAI based multilingual query interpretation.

---

## Live Demo

Swagger UI:
https://recipe-search-api-a8cwexa9fag3fyg2.westeurope-01.azurewebsites.net/swagger

---

## Deployment

Deployed on Azure App Service.

Cloud resources used:

- Azure App Service
- PostgreSQL
- Azure OpenAI

---

## Project Overview

This project provides a backend API for searching recipes from a recipe dataset.

Supported search modes:

- ingredient based search
- free text search
- mixed search
- multilingual input

The API includes:

- AI based query interpretation
- deterministic ranking
- request validation
- Swagger UI testing

The system separates AI based query understanding from deterministic retrieval and ranking.

---

## Architecture

### System Diagram and Runtime Flow

```mermaid
flowchart LR

%% Client
A["Client App | UI, Postman, Swagger"] --> B["API Layer | Controllers, DTOs, Validation, Rate Limiting"]

%% API to Application
B --> C["Application Layer | Search Orchestration, Ranking, Query Interpretation Abstraction"]

%% Query Interpretation
C -->|Query Interpretation| D["Infrastructure | Azure OpenAI Service | Translation, Ingredient Extraction, Keyword Extraction"]

%% Domain
C --> E["Domain Layer | Recipe, RecipeSearchQuery, InterpretedQuery, RankedRecipeResult"]

%% Infrastructure
E --> F["Infrastructure | PostgreSQL Repository, EF Core"]

%% Database Startup
subgraph Startup["Database Startup"]
direction LR
S1["App Service Starts"] --> S2["Apply EF Core migrations"]
end

S2 --> F

%% Search Flow
subgraph Search_Flow["Search Flow"]
direction LR
R1["Request"] --> R2["Validation"]
R2 --> R3["AI Query Interpretation"]
R3 --> R4["Recipe Retrieval"]
R4 --> R5["Deterministic Ranking"]
R5 --> R6["Top N Results"]
R6 --> R7["Response"]
end

B --> R1
R7 --> A
```

```text
src/
 ├── RecipeSearch.Api
 ├── RecipeSearch.Application
 ├── RecipeSearch.Domain
 └── RecipeSearch.Infrastructure

tests/
 └── RecipeSearch.Tests
```

### API

Responsible for:

- controllers
- request and response DTOs
- validation
- Swagger configuration
- dependency injection

### Application

Responsible for:

- search orchestration
- ranking logic
- service contracts
- query interpretation abstraction

### Domain

Contains:

- Recipe
- RecipeSearchQuery
- InterpretedQuery
- RankedRecipeResult

### Infrastructure

Responsible for:

- PostgreSQL persistence through EF Core
- Azure OpenAI query interpretation
- external service integration

---

## Ranking and Scoring

Recipe search uses deterministic scoring.

Each searched ingredient is scored by match strength:

- `+6` exact ingredient phrase match
- `+4` strong phrase or full token match within one ingredient line
- `+1` weak partial token match

Keywords are scored as:

- `+3` keyword match in recipe name
- `+2` keyword match in ingredients text

An additional `+2` bonus is added if a searched ingredient is present in the recipe name.

The final score is the sum of all matched rules.

Results with score `0` are excluded.

Results are returned in descending score order.

---

## AI Usage

AI is used only for query interpretation.

This includes:

- multilingual input normalization
- translation to English search terms
- ingredient extraction from free text
- keyword extraction from recipe intent

The prompt is designed to extract only retrieval relevant ingredients and recipe intent terms while excluding generic filler words and helper verbs.

The AI output is converted into a structured query model containing:

- normalized ingredients
- normalized keywords
- translated query
- detected language

Recipe retrieval and ranking remain deterministic.

---

## Unit Tests

Unit tests cover the core backend behavior.

Covered components:

- `RecipeSearchService`
- `RecipeRankingService`

Tests verify:

- search orchestration
- dependency interaction
- ranking order
- zero score filtering
- top limit handling
- stronger match prioritization

---

## Reproducible search baseline

The RS-01 harness uses six synthetic recipes and four labeled queries. It seeds a
connection-local temporary PostgreSQL table matching the current recipe schema,
then calls the existing EF repository and ranking service. The translated case
uses fixed English interpretation of Swedish input; no Azure OpenAI call or
model latency is included. The exclusion label is an evaluation constraint, not
an implemented filter: the current query model cannot express exclusions.
Do not use these results as evidence of allergy safety.

Run against a disposable PostgreSQL database. For example, with Docker and
PowerShell (the trust-authenticated container is bound to loopback only):

```powershell
docker run -d --rm --name recipe-baseline -e POSTGRES_HOST_AUTH_METHOD=trust -e POSTGRES_DB=rs_baseline -p 127.0.0.1:55432:5432 postgres:17
docker exec recipe-baseline pg_isready -U postgres -d rs_baseline
$env:RS_BASELINE_CONNECTION = 'Host=127.0.0.1;Port=55432;Database=rs_baseline;Username=postgres;Pooling=false'
dotnet run --project tests\RecipeSearch.Baseline\RecipeSearch.Baseline.csproj -c Release
dotnet test RecipeSearch.sln -c Release
docker stop recipe-baseline
Remove-Item Env:\RS_BASELINE_CONNECTION
```

Wait for `pg_isready` to report accepting connections before running the harness.
It fails if the connection is unavailable or current ordered IDs or candidate
counts differ from the fixture. The temporary table is removed on disconnect.
The JSON report includes input character count, labels, top IDs, recall@10,
candidate count, exclusion violations, and the actual repository query's
`EXPLAIN (ANALYZE, BUFFERS)` plan. Each query has 10 untimed warmups and 100
sequential samples, using one open connection. Nearest-rank p50 and p95 are
reported in milliseconds separately for retrieval, scoring, and their combined
elapsed time. Neither model time nor connection setup is included.

One local run on 2026-12-06 used .NET 10.0.8, Windows 10.0.26300 x64,
Intel i7-1185G7 (8 logical processors), Docker PostgreSQL 17.12 image
`sha256:97fb53376be3e4fb1a8a61421daa69dcc3bf2fa39bda3259f5245f9a455af1a9`,
and no explicit container CPU or memory limit. For each query all 6 rows were
retrieved; the plan was a sequential scan followed by a sort. Numbers are warm,
on a tiny corpus, and will vary with load; cold-cache latency was not measured.

| Case | Top IDs | Retrieval p50/p95 ms | Scoring p50/p95 ms | Combined p50/p95 ms |
| --- | --- | --- | --- | --- |
| exact | 001, 002, 003 | 2.510 / 3.437 | 0.049 / 0.087 | 2.605 / 3.493 |
| partial | 001, 006 | 2.515 / 3.290 | 0.050 / 0.097 | 2.566 / 3.350 |
| translated | 001, 002, 003 | 2.605 / 3.634 | 0.050 / 0.089 | 2.655 / 3.715 |
| hard exclusion | 001, 002, 003 | 2.725 / 3.430 | 0.047 / 0.077 | 2.771 / 3.484 |

All relevant fixture IDs appeared in the top 10, but the exclusion case also
returned recipe 003 containing peanuts. This exposes a known limitation rather
than asserting that hard exclusions work.

---

## How to Run

Run:

```bash
dotnet restore
dotnet build
dotnet run --project src/RecipeSearch.Api
```

Swagger:

```text
http://localhost:5064/swagger
```

---

## Configuration

Required configuration includes a PostgreSQL connection string and Azure OpenAI settings.

Example user secrets:

```bash
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "<postgresql-connection-string>"
dotnet user-secrets set "AzureOpenAI:Endpoint" "<endpoint>"
dotnet user-secrets set "AzureOpenAI:ApiKey" "<api-key>"
dotnet user-secrets set "AzureOpenAI:DeploymentName" "<deployment-name>"
```

---

## Example Requests

### Ingredient normalization

```json
{
    "ingredients": ["kyckling", "ris"],
    "query": "",
    "language": "sv",
    "top": 5
}
```

Expected normalized input:

```json
{
    "normalizedIngredients": ["chicken", "rice"]
}
```

### Multilingual free text interpretation

```json
{
    "ingredients": [],
    "query": "Jag vill laga något starkt med fisk och kokosmjölk",
    "language": "sv",
    "top": 5
}
```

Expected normalized input:

```json
{
    "normalizedIngredients": ["fish", "coconut milk"],
    "normalizedKeywords": ["spicy"]
}
```

---

## Current Limitations

* full dataset scan per request
* no semantic search
* ranking is fully rule based

## Next Steps

* add embeddings for recipes
* implement semantic search with pgvector
* reduce full dataset iteration before ranking
* combine semantic retrieval with rule based filtering
