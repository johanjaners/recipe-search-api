# Reproducible search baseline

This baseline records retrieval and ranking latency, candidate counts, and
ranked results before introducing SQL candidate filtering. It runs four labeled
search queries against six synthetic recipes in a local PostgreSQL Docker
container.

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

The harness fails if the connection is unavailable or the ordered IDs or
candidate counts differ from the current baseline fixture. It creates a
connection-local temporary table matching the recipe schema, which disappears
on disconnect; it does not alter the persistent schema.

## Method and metrics

The fixture has exact, partial, pretranslated Swedish, and hard-exclusion
cases. The Swedish case uses a fixed English interpretation.

The JSON report includes input character count, interpreted queries, relevant
and top IDs, candidates, recall@10, exclusion violations, and the repository
query's `EXPLAIN (ANALYZE, BUFFERS)` plan. Recall@10 is the fraction of labeled
relevant IDs in the top 10.

### Latency benchmark

Each case gets 10 untimed warmups and 100 sequential samples on one open
connection. Retrieval latency covers the PostgreSQL query and EF Core row
materialization. Ranking latency covers the deterministic C# ranker. Combined
latency spans both stages per sample. Timing uses preinterpreted queries and
starts after connection setup and seeding.

p50 is the 50th-percentile latency. At least half the samples finish within
that time. p95 is the corresponding threshold for 95%. With 100 samples sorted
from fastest to slowest, the nearest-rank method selects the 50th value for
p50 and the 95th for p95. Both are reported in milliseconds.

## Recorded results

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

The current harness deliberately asserts full-corpus candidate counts and
baseline IDs and explains the full-corpus query. A candidate-filtered variant
must adapt those assertions and explain the actual filtered query while keeping
the fixtures and measurement boundaries fixed. Report any changed relevance
or exclusion behavior explicitly; fewer candidates alone do not prove
correctness.
