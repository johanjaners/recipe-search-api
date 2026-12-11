# Reproducible search baseline

This report records an experimental comparison of full-corpus retrieval with
PostgreSQL candidate filtering and unchanged C# ranking. Production search
continues to use the full-corpus path: filtering reduced transferred rows but
did not consistently improve combined latency. Four labeled queries run on
the same six synthetic recipes and 2,000 synthetic distractors in a disposable
PostgreSQL container. The benchmark checks ordered IDs and scores, candidate
counts, query plans, and warm retrieval and ranking latency.

The benchmark-only candidate query uses parameterized literal substring
searches across names, raw ingredients, and parsed ingredient entries. It
searches individual ingredient tokens as well as keywords, keeping a broad
superset for the ranker. Empty, whitespace-only, control-character, and
non-ASCII query terms use the full-corpus path. Non-ASCII recipe rows are
retained when filtering ASCII terms because PostgreSQL and .NET case mappings
can differ. This favors correctness over selectivity and does not change
scoring or the API contract.

The hard-exclusion label is an evaluation constraint, not an implemented
filter. Do not use this baseline as evidence of allergy safety.

## Reproduce

From the repository root, with .NET 10 and Docker available, run this
PowerShell example against a disposable PostgreSQL container. Trust
authentication permits passwordless connections from any client that can
reach the container; its published host port is bound to loopback only.
The container has a unique name, an automatically assigned host port, and an
anonymous data volume removed with the container. The `finally` block stops
the container on success or failure and restores any previous connection
environment variable.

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

The harness fails if the connection is unavailable, the baseline IDs differ,
ordered IDs or scores differ between paths, or the selective case fails to
reduce transferred candidates. Additional synthetic cases check parsed and raw
ingredients, name and partial-token matches, literal wildcards and escapes,
case, Unicode, whitespace, and fallback behavior. It creates a connection-local
temporary table matching the recipe schema, which disappears on disconnect;
it does not alter the persistent schema.

## Method and metrics

The fixture has exact, partial, pretranslated Swedish, and hard-exclusion
cases. The Swedish case uses a fixed English interpretation.

The JSON report includes input length, interpreted queries, relevant IDs, top
IDs and scores, candidate counts, recall@10, exclusion violations, and both
actual repository queries' `EXPLAIN (ANALYZE, BUFFERS)` plans. Recall@10 is the
fraction of labeled relevant IDs in the top 10.

### Latency benchmark

Each path gets 10 untimed warmups and 100 sequential samples per case on one
open connection; their execution order alternates. Retrieval latency covers the
PostgreSQL query and EF Core row materialization. Ranking latency covers the
deterministic C# ranker. Combined latency spans both stages per sample. Timing
uses preinterpreted queries and starts after connection setup and seeding.

p50 is the 50th-percentile latency. At least half the samples finish within
that time. p95 is the corresponding threshold for 95%. With 100 samples sorted
from fastest to slowest, the nearest-rank method selects the 50th value for
p50 and the 95th for p95. Both are reported in milliseconds.

## Recorded experimental comparison

One run on 2026-12-07 used .NET 10.0.8, Windows 10.0.26300 x64,
Intel i7-1185G7 (8 logical processors), Docker PostgreSQL 17.12 image
`sha256:97fb53376be3e4fb1a8a61421daa69dcc3bf2fa39bda3259f5245f9a455af1a9`,
and no explicit container CPU or memory limit. The machine was shared and load
was not controlled. These warm timings are one synthetic run, not a production
latency claim; cold-cache and model latency were not measured.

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

Both paths produced the same complete ordered IDs and scores for all four
cases, and 14 edge-case checks passed. All labeled relevant IDs appeared in
the top 10.
The hard-exclusion query still returned recipe 003 containing peanuts;
exclusions remain unsupported.

Both plans used an ordered primary-key index scan over 2,006 rows with 34 local
buffer hits. The filtered plan evaluated the substring and JSON array checks
and removed 2,003, 2,004, 2,003, and 2,003 rows respectively. Its individual
`EXPLAIN ANALYZE` execution times were 14.92, 49.46, 32.98, and 14.16 ms;
the full scans were 1.15, 1.98, 1.21, and 0.77 ms. Fewer transferred rows
did not consistently yield lower retrieval or combined latency. No index or
schema change is justified by this small synthetic run alone; evaluate a
representative workload and the JSON/substring access pattern before proposing
one.

## Historical full-corpus baseline

One local run on 2026-12-06 used .NET 10.0.8, Windows 10.0.26300 x64,
Intel i7-1185G7 (8 logical processors), Docker PostgreSQL 17.12 image
`sha256:97fb53376be3e4fb1a8a61421daa69dcc3bf2fa39bda3259f5245f9a455af1a9`,
and no explicit container CPU or memory limit. For each query all 6 rows were
retrieved; the plan was a sequential scan followed by a sort. The report
emits the full plan for each new run. These numbers are warm, from a tiny
corpus, and vary with load; cold-cache latency was not measured.

| Case | Top IDs | Retrieval p50/p95 ms | Scoring p50/p95 ms | Combined p50/p95 ms |
| --- | --- | --- | --- | --- |
| exact | 001, 002, 003 | 2.510 / 3.437 | 0.049 / 0.087 | 2.605 / 3.493 |
| partial | 001, 006 | 2.515 / 3.290 | 0.050 / 0.097 | 2.566 / 3.350 |
| translated | 001, 002, 003 | 2.605 / 3.634 | 0.050 / 0.089 | 2.655 / 3.715 |
| hard exclusion | 001, 002, 003 | 2.725 / 3.430 | 0.047 / 0.077 | 2.771 / 3.484 |

All relevant fixture IDs appeared in the top 10, but the exclusion case also
returned recipe 003 containing peanuts. This exposes a known limitation rather
than asserting that hard exclusions work.

## Compare a later retrieval change

Capture a fresh baseline and candidate-filtered run on the same machine,
PostgreSQL version, corpus, interpreted queries, warmups, sample count, and
load conditions. Compare ordered top IDs, recall@10 and exclusion violations
first; then compare candidate counts, query plans, and the separate retrieval,
scoring and combined p50/p95 timings. Record both environments and actual
plans rather than treating the historical timing table as a performance
target.

Keep the fixtures and measurement boundaries fixed and report any changed
relevance or exclusion behavior explicitly; fewer candidates alone do not
prove correctness.
