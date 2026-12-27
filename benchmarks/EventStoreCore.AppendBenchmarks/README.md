# Compact append benchmark

Run from the repository root with .NET 10 and Docker available.

```sh
dotnet run -c Release --project benchmarks/EventStoreCore.AppendBenchmarks -p:GeneratePackageOnBuild=false
```

The program starts an isolated PostgreSQL 17 container, creates the schema,
and seeds history directly in PostgreSQL. It warms up with five appends to a
separate stream. Each measured call uses a fresh EF Core context and appends
one small event with a new caller-supplied ID and an exact expected version.
The same stream grows by one event on each of five consecutive writes.
Timing covers `AppendAsync(AppendOperation)` through commit. Setup, context
creation, and counting tracked entries are outside the timer.

## Two local runs

The baseline used the same harness against commit `ccd89bf`. Each pair shows
the medians from two runs of five writes each. The tracked counts after the
first write were identical across runs.

| Initial events | Baseline ms | Compact ms | Baseline KiB | Compact KiB | Tracked before → after |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 100 | 8.48 / 6.01 | 3.13 / 15.93 | 539.2 / 539.5 | 90.1 / 92.0 | 102 → 2 |
| 10,000 | 160.54 / 261.91 | 2.08 / 3.60 | 43,316.1 / 44,885.6 | 90.1 / 90.0 | 10,002 → 2 |
| 100,000 | 8,308.69 / 7,012.42 | 2.13 / 2.61 | 426,646.9 / 426,653.7 | 90.7 / 90.0 | 100,002 → 2 |

Allocation deltas use `GC.GetTotalAllocatedBytes` across the process and may
include background work. Latency depends on the machine and Docker setup.
At 100 events the second run was slower on the compact path. More samples
would be needed to draw a latency conclusion for small streams.
The workload excludes snapshots, projections, concurrent writers, and calls
that return the complete stream. Regression tests check event materialization
and snapshot state independently of timings.
