# Reproducible search baseline

This report compares full-corpus retrieval with PostgreSQL candidate filtering, using the same C# ranker.

- **Result:** filtering reduced transferred rows but did not consistently improve combined latency, so production search keeps the full-corpus path.
- **Setup:** twelve labeled queries over sixteen synthetic recipes plus 2,000 synthetic distractors in a disposable PostgreSQL container. The RS-01 and RS-02 runs below used the original four queries and six recipes; the RS-03A section extends them.
- **RS-03A:** on this synthetic fixture, 14 of 17 relevant IDs appeared in the top five; all three synonym queries missed.
- **Checks:** ordered IDs and scores, candidate counts, query plans, and warm retrieval and ranking latency.

The benchmark-only candidate query:

- Uses parameterized literal substring searches over names, raw ingredients, and parsed ingredient entries.
- Searches individual ingredient tokens and keywords, keeping a broad superset for the ranker.
- Uses the full-corpus path for empty, whitespace-only, control-character, and non-ASCII query terms.
- Retains non-ASCII recipe rows when filtering ASCII terms, because PostgreSQL and .NET case mappings can differ. This favors correctness over selectivity.
- Does not change scoring or the API contract.

The hard-exclusion label is an evaluation constraint, not an implemented filter. Do not use this baseline as evidence of allergy safety.
## Reproduce

Run from the repository root with .NET 10 and Docker, against a disposable pgvector-enabled PostgreSQL container:

- Trust authentication allows passwordless connections, and the published port is bound to loopback only.
- The container has a unique name, an automatic host port, and an anonymous volume removed with it.
- The `finally` block stops the container and restores any previous connection variable, on success or failure.
```powershell
$name = 'recipe-baseline-' + [guid]::NewGuid().ToString('N')
$containerId = $null
$previousConnection = $env:RS_BASELINE_CONNECTION
try {
    $containerId = docker run -d --rm --name $name -e POSTGRES_HOST_AUTH_METHOD=trust -e POSTGRES_DB=rs_baseline -p 127.0.0.1::5432 pgvector/pgvector:pg17@sha256:5b07d56d9dff59b4dcfa6bb385f1870c9c4a2f30389bab4444e8d361e0739061
    if ($LASTEXITCODE -ne 0) { throw 'Could not start PostgreSQL.' }
    $ready = $false
    for ($i = 0; $i -lt 30; $i++) {
        docker exec $containerId pg_isready -h 127.0.0.1 -U postgres -d rs_baseline *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw 'PostgreSQL did not become ready.' }
    docker exec $containerId psql -U postgres -d rs_baseline -c 'CREATE EXTENSION vector'
    if ($LASTEXITCODE -ne 0) { throw 'Could not install vector in disposable PostgreSQL.' }
    $binding = docker port $containerId 5432/tcp
    if ($LASTEXITCODE -ne 0 -or $binding -notmatch '^127\.0\.0\.1:(\d+)$') {
        throw 'Could not determine the PostgreSQL host port.'
    }
    $env:RS_BASELINE_CONNECTION = "Host=127.0.0.1;Port=$($Matches[1]);Database=rs_baseline;Username=postgres;Pooling=false"
    dotnet run --project tests\RecipeSearch.Baseline\RecipeSearch.Baseline.csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw 'The baseline failed.' }
    dotnet test RecipeSearch.sln -c Release
    if ($LASTEXITCODE -ne 0) { throw 'The tests failed.' }
}
finally {
    $env:RS_BASELINE_CONNECTION = $previousConnection
    if ($containerId) {
        docker stop $containerId
        if ($LASTEXITCODE -ne 0) { Write-Error "Could not stop container $containerId; remove it manually." }
    }
}
```

The harness fails if:

- the connection is unavailable or the baseline IDs differ,
- ordered IDs or scores differ between paths,
- the selective case does not reduce transferred candidates,
- the pgvector extension is not preinstalled or the exact cosine query fails.

Extra synthetic cases cover parsed and raw ingredients, name and partial-token matches, literal wildcards and escapes, case, Unicode, whitespace, and fallback. It uses a connection-local temporary table matching the recipe schema and does not alter the persistent schema.
## Method and metrics

- **Fixture cases:** twelve, listed in the RS-03A section. The first four (exact, partial, pretranslated Swedish, hard exclusion) are the RS-01 cases.
- **JSON report:** input length, category, interpreted queries, relevant IDs, top IDs and scores, missed IDs, non-relevant top IDs, candidate counts, recall@5, exclusion violations, and the `EXPLAIN (ANALYZE, BUFFERS)` plan of both repository queries.
- **Recall@5:** the fraction of labeled relevant IDs in the top 5. RS-01 and RS-02 reported recall@10 over the same four cases; none of them had more than three results, so the two measures are equal there.
### Latency benchmark

- **Sampling:** per path and case, 10 untimed warmups and 100 sequential samples on one open connection, with alternating execution order.
- **Retrieval latency:** the PostgreSQL query plus EF Core row materialization.
- **Ranking latency:** the deterministic C# ranker.
- **Combined latency:** both stages per sample.
- **Timing:** uses preinterpreted queries and starts after connection setup and seeding.
- **Percentiles:** p50 is the latency at or under which at least half the samples finish, and p95 the same for 95%. With 100 samples sorted fastest to slowest, nearest-rank takes the 50th and 95th values. Both are in milliseconds.
## RS-01 — Original baseline

One local run on 2026-12-06:

- **Environment:** same as the 2026-12-07 run.
- **Retrieval:** all 6 rows per query, as a sequential scan followed by a sort. The report emits the full plan for each new run.
- **Limits:** warm numbers from a tiny corpus that vary with load. Cold-cache latency was not measured.

| Case | Top IDs | Retrieval p50/p95 ms | Scoring p50/p95 ms | Combined p50/p95 ms |
| --- | --- | --- | --- | --- |
| exact | 001, 002, 003 | 2.510 / 3.437 | 0.049 / 0.087 | 2.605 / 3.493 |
| partial | 001, 006 | 2.515 / 3.290 | 0.050 / 0.097 | 2.566 / 3.350 |
| translated | 001, 002, 003 | 2.605 / 3.634 | 0.050 / 0.089 | 2.655 / 3.715 |
| hard exclusion | 001, 002, 003 | 2.725 / 3.430 | 0.047 / 0.077 | 2.771 / 3.484 |

All relevant fixture IDs appeared in the top 10, but the exclusion case also returned recipe 003, which contains peanuts. This is a known limitation, not evidence that hard exclusions work.

## RS-02 — SQL candidate filtering comparison

One run on 2026-12-07:

- **Environment:** .NET 10.0.8, Windows 10.0.26300 x64, Intel i7-1185G7 (8 logical processors), Docker PostgreSQL 17.12 image `sha256:97fb53376be3e4fb1a8a61421daa69dcc3bf2fa39bda3259f5245f9a455af1a9`, no explicit container CPU or memory limit.
- **Limits:** shared machine with uncontrolled load. Warm timings from one synthetic run, not a production latency claim. Cold-cache and model latency were not measured.


| Case | Candidates full / filtered | Retrieval p50/p95 ms full | Retrieval p50/p95 ms filtered | Ranking p50/p95 ms full | Ranking p50/p95 ms filtered |
| --- | --- | --- | --- | --- | --- |
| exact | 2006 / 3 | 49.43 / 72.53 | 19.64 / 32.48 | 9.48 / 18.66 | 0.06 / 0.21 |
| partial | 2006 / 2 | 27.50 / 72.28 | 43.53 / 121.38 | 4.65 / 15.05 | 0.03 / 0.08 |
| translated | 2006 / 3 | 18.67 / 38.72 | 28.35 / 60.58 | 2.72 / 11.25 | 0.03 / 0.07 |
| hard exclusion | 2006 / 3 | 16.32 / 25.48 | 19.95 / 30.87 | 2.11 / 8.69 | 0.02 / 0.04 |

| Case | Combined p50/p95 ms full | Combined p50/p95 ms filtered | Ordered IDs: scores, both paths |
| --- | --- | --- | --- |
| exact | 59.24 / 85.21 | 19.71 / 32.54 | 001:8, 002:8, 003:4 |
| partial | 34.06 / 79.37 | 43.57 / 121.42 | 001:6, 006:4 |
| translated | 22.13 / 42.84 | 28.41 / 60.61 | 001:11, 002:8, 003:7 |
| hard exclusion | 19.60 / 30.49 | 19.98 / 30.88 | 001:8, 002:8, 003:4 |

- Both paths returned the same ordered IDs and scores for all four cases, and 14 edge-case checks passed.
- All labeled relevant IDs appeared in the top 10.
- The hard-exclusion query still returned recipe 003, which contains peanuts. Exclusions remain unsupported.
- Both plans used an ordered primary-key index scan over 2,006 rows with 34 local buffer hits.
- The filtered plan evaluated the substring and JSON array checks and removed 2,003, 2,004, 2,003, and 2,003 rows respectively.
- `EXPLAIN ANALYZE` execution times were 14.92, 49.46, 32.98, and 14.16 ms filtered, versus 1.15, 1.98, 1.21, and 0.77 ms for the full scans.
- Fewer transferred rows did not consistently lower retrieval or combined latency. This small synthetic run does not justify an index or schema change. Evaluate a representative workload and the JSON/substring access pattern first.
## RS-03A — Twelve-query retrieval baseline

Purpose: a lexical reference for the planned semantic retrieval work (Azure OpenAI embeddings, pgvector, hybrid keyword and vector retrieval, then evaluation). No embeddings, hybrid retrieval, or deployment change is part of this slice.

**Fixture.** One fixed synthetic fixture: recipes 001-016 ([BaselineFixture.cs](../tests/RecipeSearch.Baseline/BaselineFixture.cs)) plus 2,000 identical "Vegetable dish" distractors added by [BaselineRunner.cs](../tests/RecipeSearch.Baseline/BaselineRunner.cs), 2,016 rows. Recipes 007-016 mix Swedish and English names and ingredients. Queries are fixed, preinterpreted `InterpretedQuery` values, so interpretation is deterministic and no model is called. Relevant IDs were written from fixture content and query intent before any run. They are not copied from ranker output.

**Run.** 2026-12-19, same environment as the earlier runs: .NET 10.0.8, Windows 10.0.26300 x64, 8 logical processors, Docker PostgreSQL 17.12 (same image digest, no container limits), shared machine with uncontrolled load. Each case had 10 untimed warmups and 100 samples, warm only. Retrieval and ranking were timed as separate stages and summed per sample (combined). Interpretation and model latency were not measured. The top-N is 5.

| Query | Category | Intent: relevant | Actual top 5 (ID:score) | Missed | Other results |
| --- | --- | --- | --- | --- | --- |
| exact: `fish` | exact | 001, 002 | 001:8, 002:8, 003:4 | none | 003 |
| partial: `coconut milk` | exact | 001, 006 | 001:6, 006:4 | none | none |
| translated: `fisk curry` (as `fish` + `curry`) | Swedish | 001, 003 | 001:11, 002:8, 003:7 | none | 002 |
| hard exclusion: `fish without peanuts` | exact | 001, 002 | 001:8, 002:8, 003:4 | none | 003 (contains peanuts) |
| `recept med lax och dill` (as `salmon`, `dill`) | Swedish | 010, 011 | 010:8, 011:8 | none | none |
| `pannkakor` (keyword) | Swedish | 008 | 008:3 | none | none |
| `köttbullar med grädde` (as `cream`, keyword `köttbullar`) | Swedish | 007 | 011:6, 007:3 | none | 011 |
| `ground beef` | synonym | 007 (`köttfärs`) | 012:1 | 007 | 012 |
| `mushroom soup` (as `mushroom`, keyword `soup`) | synonym | 015 (`Svampsoppa`) | 013:8, 005:3 | 015 | 013, 005 |
| `garbanzo beans` | synonym | 016 (`chickpeas`) | none | 016 | none |
| `lingonberries` | exact | 014 | 014:6 | none | none |
| `parmesan` | exact | 013 | 013:6 | none | none |

Relevance: 9 of 12 queries had every relevant ID in the top 5 (recall@5 1.0). The three synonym queries `ground beef`, `mushroom soup`, and `garbanzo beans` missed their only relevant recipe (recall@5 0.0). Overall, 14 of 17 labeled relevant IDs were found in the top 5. The hard-exclusion query still returned 003, which contains peanuts. The Swedish queries succeeded only because the fixed interpretation supplied English terms or the Swedish word itself; `lax` (010) was found only through `dill`.

Latency (ms, p50 / p95, full-corpus path over 2,016 rows, warm):

| Query | Retrieval | Ranking | Combined |
| --- | --- | --- | --- |
| exact | 22.86 / 43.02 | 4.10 / 7.52 | 27.04 / 50.67 |
| partial | 8.96 / 18.47 | 1.55 / 5.05 | 10.85 / 21.33 |
| translated | 8.13 / 14.40 | 0.94 / 3.36 | 9.77 / 15.95 |
| hard exclusion | 8.39 / 14.84 | 0.83 / 4.05 | 9.73 / 15.97 |
| sv-salmon-dill | 8.40 / 12.72 | 2.03 / 7.57 | 11.57 / 17.86 |
| sv-pancakes | 9.08 / 15.63 | 0.37 / 0.51 | 9.49 / 16.06 |
| sv-meatballs-cream | 11.21 / 22.08 | 2.55 / 8.79 | 15.02 / 24.74 |
| synonym-minced-meat | 9.14 / 15.54 | 1.54 / 5.76 | 11.59 / 20.22 |
| synonym-mushroom-soup | 17.14 / 54.94 | 2.43 / 9.92 | 19.69 / 57.48 |
| synonym-garbanzo | 18.72 / 33.53 | 3.16 / 11.38 | 23.27 / 38.39 |
| exact-lingonberries | 12.43 / 20.66 | 1.97 / 8.70 | 15.53 / 22.59 |
| exact-parmesan | 12.23 / 28.08 | 1.77 / 7.00 | 14.82 / 30.39 |

- The benchmark-only candidate-filter path was also run. It returned identical ordered IDs and scores in all 12 cases, and the 14 edge-case checks passed. Its latencies are in the JSON report and are not repeated here, because RS-02 already concluded that filtering does not justify a change.
- Variation within a run is large (for example p95 is 2-4 times p50), so differences of a few milliseconds between queries are not meaningful. Timings come from one run on a shared machine and are not a production latency claim.
- The twelve queries are a small hand-labeled set. Use them to compare retrieval strategies on the same fixture, not to estimate production relevance.

Rerun with the steps in [Reproduce](#reproduce). To save the full JSON report, redirect the output of the `dotnet run` step. The earlier RS-01 and RS-02 sections remain as the historical record.

## RS-03B — Exact pgvector reference

This adds an internal exact cosine path and a repeatable synthetic-vector fixture backfill. It does not change the default API search or ranking. The PR benchmark uses `pgvector/pgvector:pg17` (digest `sha256:5b07d56d9dff59b4dcfa6bb385f1870c9c4a2f30389bab4444e8d361e0739061`), PostgreSQL 17.12, pgvector 1.0.0, .NET 10.0.8, Windows 10.0.26300 x64, and 8 logical processors. No explicit container CPU/memory limit was set.

**Important limit:** no Azure OpenAI embedding request was made. The repeatable run uses a deterministic synthetic hash-vector generator, not a language model. Its token-hash overlap is useful for exercising storage, validation, exact cosine ordering, ties, backfill, and the 12-query report; its results are not evidence of semantic relevance, model performance, or production latency. The same runner has a separate live Azure option, guarded by explicit CLI confirmation and restricted to a loopback disposable database. Do not use it until the embedding deployment/model version and a hard usage/spend budget are approved.

**Run.** The harness created the separate temporary `RecipeEmbeddings` table, inserted the same 2,016 fixture rows, generated 2,016 deterministic 1,536-dimensional vectors in 63 committed batches (32 rows each), then ran each preinterpreted query through an exact cosine scan. All 12 queries used 10 untimed warmups and 100 measured retrievals. Candidate count was 2,016 for every query; the timing includes the model-identity guard, exact PostgreSQL ordering and EF materialization, but excludes query-vector generation, fixture setup, and any live-model latency. Nearest-rank p50/p95 are reported in milliseconds. There was no HNSW or other approximate index.

| Query | Top 5 IDs (synthetic hash vectors) | Missed relevant IDs | Recall@5 | Exclusion violation | Retrieval p50/p95 ms |
| --- | --- | --- | ---: | --- | ---: |
| exact | 002, 001, d01600, 003, 004 | — | 1.00 | — | 37.6 / 57.7 |
| partial | 006, 001, d01792, 002, 003 | — | 1.00 | — | 33.2 / 48.1 |
| translated | 001, 002, 003, d01600, 004 | — | 1.00 | — | 33.7 / 57.5 |
| hard exclusion | 002, 001, d01600, 003, 004 | — | 1.00 | 003 (peanuts) | 27.7 / 51.1 |
| sv-salmon-dill | 011, 010, d00347, d00602, d00857 | — | 1.00 | — | 29.0 / 38.4 |
| sv-pancakes | 008, d00900, 001, 002, 003 | — | 1.00 | — | 31.2 / 94.4 |
| sv-meatballs-cream | d00302, 011, d00136, d00220, d00288 | 007 | 0.00 | — | 28.4 / 48.7 |
| synonym-minced-meat | 012, d00499, d00981, d01344, 001 | 007 | 0.00 | — | 27.4 / 38.5 |
| synonym-mushroom-soup | 013, 015, 005, d00534, d00621 | — | 1.00 | — | 23.3 / 39.2 |
| synonym-garbanzo | d01193, 001, 002, 003, 004 | 016 | 0.00 | — | 23.6 / 38.1 |
| exact-lingonberries | 014, d01074, d01422, 001, 002 | — | 1.00 | — | 33.2 / 60.1 |
| exact-parmesan | d00731, 013, 001, 002, 003 | — | 1.00 | — | 26.1 / 37.8 |

The synthetic path found 14 of 17 labeled IDs in the top five (9 of 12 queries had full recall), like the lexical baseline on this fixture; the tie does not indicate equivalent semantic retrieval. The hard-exclusion query still returned recipe 003. Exclusions remain evaluation labels only. The measured retrieval p50 range was 23.3–37.6 ms and p95 range 37.8–94.4 ms on this shared machine; these are a local exact-scan plumbing result, not a production performance claim.

The original report included both lexical and vector corpus sizes and flagged differing populations. The bounded comparison below uses the same population for every strategy.

## RS-03C — Bounded semantic comparison

Use the [disposable PostgreSQL setup](#reproduce) and add `-- --compare-semantic` to the benchmark invocation for an offline check. Use the same flags with the [approved live mode](semantic-search.md#bounded-live-comparison) when authorized. The no-argument benchmark remains the 2,016-recipe historical reference.

- **Fixture:** all 12 preinterpreted cases and the same 24 synthetic recipe rows for each strategy: the 16 original recipes and the first eight vegetable distractors. Both rankers use the same IDs and relevance/exclusion labels, established before the comparison.
- **Strategies:** full-corpus lexical C# ranking, exact cosine top five, and equal-weight RRF of the two top-five lists. The SQL-filtered lexical result is still checked against the full lexical path.
- **Report:** ordered top IDs, recall@5, misses, non-relevant IDs, labeled ingredient exclusion violations, and candidate counts. The vector candidate count describes the rows available for the exact scan; the fusion count is the distinct union of the two shortlists.
- **Timing:** 10 warmups and 100 sequential samples per case, with rotating path order. The vector time includes model-ID validation and the cosine query, not embedding. Combined hybrid time covers both retrievals, C# lexical ranking, and fusion on the same open connection. In live mode, query embedding latency is measured separately from immediately before the SDK call until the vector is returned, excluding pacing; backfill elapsed time includes pacing, retries, and writes. None of these timings measure a public HTTP request or cold-cache behavior.

This small, synthetic comparison does not establish production-scale performance or allergy safety. Query interpretation is fixed; the labeled hard exclusion is not passed to the rankers as a filter. Synthetic hash vectors exercise the comparison but cannot determine whether to enable hybrid retrieval.

### Offline verification

One run on 2027-01-01 used .NET 10.0.8, Windows 10.0.26300 with eight logical processors, and the pinned Docker PostgreSQL 17.12 image above. Latency columns show the range of per-query warm percentiles in milliseconds, not a pooled percentile.

| Strategy | Relevant IDs in top 5 | Queries with full recall@5 | p50 range (ms) | p95 range (ms) |
| --- | ---: | ---: | ---: | ---: |
| Lexical retrieval + ranking | 14/17 | 9/12 | 1.71-2.71 | 2.28-5.28 |
| Exact cosine, synthetic hash vectors | 15/17 | 10/12 | 3.89-6.56 | 5.25-10.88 |
| Hybrid retrieval + ranking + fusion, synthetic hash vectors | 15/17 | 10/12 | 5.64-9.03 | 7.37-18.92 |

Both vector-backed strategies recovered `015` for `mushroom soup`, but missed the labeled results for `ground beef` and `garbanzo beans`. With no lexical match and identical synthetic-vector distances for `garbanzo beans`, the hybrid top five were the first five IDs, none relevant. All three strategies returned `003` (peanuts) for the hard-exclusion case. These results verify the reporting and illustrate the limits of rank fusion; they do not measure language-model relevance or embedding latency.

### Live Azure comparison

One approved run on 2027-01-01 used the same fixture, machine, and pinned PostgreSQL 17.12 image. It embedded the 24 recipes and 12 queries with the Azure OpenAI `text-embedding-3-large` deployment (model version 1, 1,536 dimensions, Global Standard). Latency columns use the same per-query ranges as above.

| Strategy | Relevant IDs in top 5 | Queries with full recall@5 | Results returned / non-relevant | p50 range (ms) | p95 range (ms) |
| --- | ---: | ---: | ---: | ---: | ---: |
| Lexical retrieval + ranking | 14/17 | 9/12 | 21 / 7 | 1.21-2.82 | 2.02-4.94 |
| Exact cosine, Azure embeddings | 17/17 | 12/12 | 60 / 43 | 2.86-6.54 | 4.12-12.55 |
| Hybrid retrieval + ranking + fusion | 17/17 | 12/12 | 60 / 43 | 4.05-8.91 | 5.91-16.17 |

Ordered top-5 IDs by case (lexical ranking can return fewer than five):

| Case | Relevant | Lexical | Exact cosine | Hybrid |
| --- | --- | --- | --- | --- |
| exact | 001, 002 | 001, 002, 003 | 002, 001, 003, 011, 010 | 001, 002, 003, 011, 010 |
| partial | 001, 006 | 001, 006 | 006, 001, 003, 004, 005 | 001, 006, 003, 004, 005 |
| translated | 001, 003 | 001, 002, 003 | 001, 003, 002, 004, 011 | 001, 002, 003, 004, 011 |
| hard-exclusion | 001, 002 | 001, 002, 003 | 002, 001, 003, 011, 010 | 001, 002, 003, 011, 010 |
| sv-salmon-dill | 010, 011 | 010, 011 | 011, 010, 002, 001, 016 | 010, 011, 002, 001, 016 |
| sv-pancakes | 008 | 008 | 008, 007, 009, 010, 015 | 008, 007, 009, 010, 015 |
| sv-meatballs-cream | 007 | 011, 007 | 007, 015, 010, 009, 011 | 007, 011, 015, 010, 009 |
| synonym-minced-meat | 007 | 012 | 012, 007, 004, d00007, 005 | 012, 007, 004, d00007, 005 |
| synonym-mushroom-soup | 015 | 013, 005 | 005, 013, 015, d00002, d00000 | 005, 013, 015, d00002, d00000 |
| synonym-garbanzo | 016 | - | 016, 003, 004, d00007, d00005 | 016, 003, 004, d00007, d00005 |
| exact-lingonberries | 014 | 014 | 014, 010, 015, 009, 007 | 014, 010, 015, 009, 007 |
| exact-parmesan | 013 | 013 | 013, 002, 011, 003, d00007 | 013, 002, 011, 003, d00007 |

Missed and non-relevant IDs by case. Exact cosine and hybrid missed no labeled ID, and returned the same non-relevant IDs for each case; only the order differs for `sv-meatballs-cream`.

| Case | Lexical missed | Lexical non-relevant | Exact cosine and hybrid non-relevant |
| --- | --- | --- | --- |
| exact | - | 003 | 003, 011, 010 |
| partial | - | - | 003, 004, 005 |
| translated | - | 002 | 002, 004, 011 |
| hard-exclusion | - | 003 | 003, 011, 010 |
| sv-salmon-dill | - | - | 002, 001, 016 |
| sv-pancakes | - | - | 007, 009, 010, 015 |
| sv-meatballs-cream | - | 011 | 015, 010, 009, 011 (hybrid: 011, 015, 010, 009) |
| synonym-minced-meat | 007 | 012 | 012, 004, d00007, 005 |
| synonym-mushroom-soup | 015 | 013, 005 | 005, 013, d00002, d00000 |
| synonym-garbanzo | 016 | - | 003, 004, d00007, d00005 |
| exact-lingonberries | - | - | 010, 015, 009, 007 |
| exact-parmesan | - | - | 002, 011, 003, d00007 |

IDs starting with `d` are synthetic distractor recipes.

- **Relevance:** exact cosine and RRF found every labeled ID, including `007` for `ground beef`, `015` for `mushroom soup`, and `016` for `garbanzo beans`. Lexical ranking missed all three. No query lost recall@5 under hybrid retrieval.
- **Precision:** vector search always fills five slots, so the hybrid results include neighbors with no lexical match. Across the 12 queries, lexical ranking returned 21 results with 7 non-relevant; hybrid retrieval returned 60 with 43 non-relevant.
- **Exclusions:** each strategy returned `003` (peanuts) for the hard-exclusion case. Hybrid retrieval adds no exclusion violation beyond the lexical result, but no strategy enforces exclusions.
- **Model latency:** query embedding took 156-668 ms per query; p50 188 ms and p95 668 ms, with the highest value on the first query. The measurement starts immediately before the SDK call and stops when the vector returns. The bounded backfill of 24 recipes took 30.3 s, mostly the 1.25 s request spacing.
- **Usage:** 36 of the approved 60 provider attempts, with no retries, and 958 UTF-8 bytes submitted. Byte count is an upper bound for the 7,680-token allowance; billed tokens were not read from the provider. At US$0.13 per million input tokens, that bound is below US$0.0002.

**Decision:** the predeclared gate passed. RRF recovered previously missed synonym IDs, raised recall@5 from 14/17 to 17/17, reduced no query's recall, and added no exclusion violation. The API therefore includes [default-off hybrid retrieval](semantic-search.md#default-off-hybrid-retrieval). Enabling it by default is not justified yet: the gain comes from 24 rows and 12 queries, precision falls because vector neighbors fill every slot, and exclusions are not enforced.

## Compare a later retrieval change

- Capture a fresh baseline and candidate-filtered run on the same machine, PostgreSQL version, corpus, interpreted queries, warmups, sample count, and load.
- Compare ordered top IDs, recall@5, and exclusion violations first.
- Then compare candidate counts, query plans, and separate retrieval, scoring, and combined p50/p95.
- Record both environments and actual plans. Do not treat the historical timings as a target.
- Keep fixtures and measurement boundaries fixed, and report any change in relevance or exclusion behavior. Fewer candidates alone do not prove correctness.