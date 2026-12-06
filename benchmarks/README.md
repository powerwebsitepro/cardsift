# Benchmarks

Measures how fast the detector (`Cardsift.Detection`) processes data, without disk I/O. The input is 64 MB,
fed in 1 MB chunks the way the scanner reads files.

```powershell
dotnet run -c Release --project benchmarks/Cardsift.Benchmarks -- --filter '*'
```

Add `--job short` for a quicker, less precise run.

| Input | What it is |
|---|---|
| `log-text` | A typical ASCII log line repeated (dates, times, ids, amounts) |
| `utf16-text` | The same kind of line in UTF-16 |
| `random-binary` | Random bytes |
| `digits-heavy` | Worst case: digit groups that look like card numbers on every line |

## Results

Intel Core Ultra 7 155U laptop, .NET 10, `--job short`, December 2026:

| Input | Time for 64 MB | Throughput |
|---|---:|---:|
| `log-text` | 162 ms | ~395 MB/s |
| `utf16-text` | 217 ms | ~295 MB/s |
| `random-binary` | 82 ms | ~780 MB/s |
| `digits-heavy` | 547 ms | ~117 MB/s |

No memory is allocated while scanning.

This is the detector alone. A real scan also reads files from disk and, by default, runs in Windows background
mode at low priority, so it is usually slower. The project is not in `Cardsift.slnx` and is not built by CI.
