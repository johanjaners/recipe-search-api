# Reproducible search baseline

This report compares full-corpus retrieval with PostgreSQL candidate filtering, using the same C# ranker.

- **Result:** filtering reduced transferred rows but did not consistently improve combined latency, so production search keeps the full-corpus path.
- **Setup:** four labeled queries over six synthetic recipes plus 2,000 synthetic distractors in a disposable PostgreSQL container.
- **Checks:** ordered IDs and scores, candidate counts, query plans, and warm retrieval and ranking latency.

The benchmark-only candidate query:

- Uses parameterized literal substring searches over names, raw ingredients, and parsed ingredient entries.
- Searches individual ingredient tokens and keywords, keeping a broad superset for the ranker.
- Uses the full-corpus path for empty, whitespace-only, control-character, and non-ASCII query terms.
- Retains non-ASCII recipe rows when filtering ASCII terms, because PostgreSQL and .NET case mappings can differ. This favors correctness over selectivity.
- Does not change scoring or the API contract.

The hard-exclusion label is an evaluation constraint, not an implemented filter. Do not use this baseline as evidence of allergy safety.
## Reproduce

Run from the repository root with .NET 10 and Docker, against a disposable PostgreSQL container:

- Trust authentication allows passwordless connections, and the published port is bound to loopback only.
- The container has a unique name, an automatic host port, and an anonymous volume removed with it.
- The `finally` block stops the container and restores any previous connection variable, on success or failure.
```powershell
$name = 'recipe-baseline-' + [guid]::NewGuid().ToString('N')
$containerId = $null
$previousConnection = $env:RS_BASELINE_CONNECTION
try {
    $containerId = docker run -d --rm --name $name -e POSTGRES_HOST_AUTH_METHOD=trust -e POSTGRES_DB=rs_baseline -p 127.0.0.1::5432 postgres:17
    if ($LASTEXITCODE -ne 0) { throw 'Could not start PostgreSQL.' }
    $ready = $false
    for ($i = 0; $i -lt 30; $i++) {
        docker exec $containerId pg_isready -U postgres -d rs_baseline *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw 'PostgreSQL did not become ready.' }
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
- the selective case does not reduce transferred candidates.

Extra synthetic cases cover parsed and raw ingredients, name and partial-token matches, literal wildcards and escapes, case, Unicode, whitespace, and fallback. It uses a connection-local temporary table matching the recipe schema and does not alter the persistent schema.
## Method and metrics

- **Fixture cases:** exact, partial, pretranslated Swedish (fixed English interpretation), and hard exclusion.
- **JSON report:** input length, interpreted queries, relevant IDs, top IDs and scores, candidate counts, recall@10, exclusion violations, and the `EXPLAIN (ANALYZE, BUFFERS)` plan of both repository queries.
- **Recall@10:** the fraction of labeled relevant IDs in the top 10.
### Latency benchmark

- **Sampling:** per path and case, 10 untimed warmups and 100 sequential samples on one open connection, with alternating execution order.
- **Retrieval latency:** the PostgreSQL query plus EF Core row materialization.
- **Ranking latency:** the deterministic C# ranker.
- **Combined latency:** both stages per sample.
- **Timing:** uses preinterpreted queries and starts after connection setup and seeding.
- **Percentiles:** p50 is the latency at or under which at least half the samples finish, and p95 the same for 95%. With 100 samples sorted fastest to slowest, nearest-rank takes the 50th and 95th values. Both are in milliseconds.
## Recorded experimental comparison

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
## Historical full-corpus baseline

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
## Compare a later retrieval change

- Capture a fresh baseline and candidate-filtered run on the same machine, PostgreSQL version, corpus, interpreted queries, warmups, sample count, and load.
- Compare ordered top IDs, recall@10, and exclusion violations first.
- Then compare candidate counts, query plans, and separate retrieval, scoring, and combined p50/p95.
- Record both environments and actual plans. Do not treat the historical timings as a target.
- Keep fixtures and measurement boundaries fixed, and report any change in relevance or exclusion behavior. Fewer candidates alone do not prove correctness.