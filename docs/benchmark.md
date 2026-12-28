# What does a batch cost?

[Experiments.Benchmark](../src/Lab/Experiments.cs) measures one local fund with a fixed command sequence. Each design gets a fresh database and a discarded warm-up round. The starting design rotates every round. Schema creation and process startup happen outside the timers.

```sh
dotnet run --project src/Lab -c Release -- bench --rounds 10 --csv results/benchmark.csv
```

| Phase | Measured work |
| --- | --- |
| `write_30_ms` | Ten proposals of 8 credits, each followed by two peer approvals |
| `project_ms` | One catch-up pass over all 40 events in the event design. The other four update their view synchronously during writes |
| `read_20_ms` | Twenty full query-side reads |
| `total_ms` | Sum of the three phase durations in that round |

Each run checks for ten grants, 80 reserved credits and 20 available. Connection open and close costs are included. Each operation uses an unpooled SQLite connection. No provider delivery, browser rendering, JSON trace formatting, HTTP request or concurrent load is timed.

## Included example

The [raw CSV](../samples/benchmark.csv) contains 35 observations from seven measured rounds in one shared Linux x64 environment with .NET SDK 10.0.405 and a Release build. This table uses milliseconds. The notebook plots all the points so the variation stays visible.

| Design | Median writes | Median project | Median reads | Median batch | Batch range |
| --- | ---: | ---: | ---: | ---: | ---: |
| script | 7.37 | 0.00 | 4.68 | 12.05 | 10.02–19.35 |
| layered | 10.08 | 0.00 | 4.88 | 14.87 | 11.49–29.61 |
| hexagonal | 10.19 | 0.00 | 4.27 | 15.52 | 10.57–22.03 |
| modular | 10.82 | 0.00 | 4.62 | 14.84 | 12.09–17.80 |
| events | 9.92 | 1.42 | 4.35 | 15.69 | 12.03–21.40 |

The median batch was 12.05 ms for the script and 14.87 ms for the layered workflow. Their ranges overlapped. Both use the same tables and read path, so start there when asking how much the service split costs. Seven observations cannot isolate a small abstraction cost from file I/O, scheduling and runtime noise. The median of the per-round sums may differ from the sum of the phase medians.

The other implementations also change storage format and duties. The modular design persists ten outgoing transfers. The event design rebuilds the write state from a growing stream on each command. The hexagonal snapshot rewrites all grants. The resulting times describe these implementations and this workload.

## A more demanding experiment

Vary the number of grants while holding total credits fixed. One way is to add rejected requests, which still lengthen the history without consuming the balance. Keep approval and rejection counts identical across designs. Measure each phase at 10, 100 and 1,000 requests, retain raw samples, and compare growth curves. For claims about tail latency, record individual command timings under a specified load separately.
