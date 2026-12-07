# Fuzzing the detector

[SharpFuzz](https://github.com/Metalnem/sharpfuzz) with libFuzzer feeds the detector millions of generated inputs
and checks these properties for every one (`FuzzTarget.cs`):

1. **No crash** on any input.
2. **Chunking doesn't matter**: scanning in three random chunks finds exactly the same as scanning in one piece.
3. **Findings are always masked**: right length, and only the first 6 (or 1) and last 4 digits shown.
4. **Locations are valid**: offset inside the input, line number 1 or more.
5. **Redaction is complete**: redacting already-redacted text changes nothing.

The `Nightly` workflow runs it for 30 minutes on Linux (the detector has no Windows code). Crashing inputs are
uploaded as a workflow artifact, and an issue is opened.

## Quick local check (any OS)

Runs the same properties on generated inputs without libFuzzer:

```powershell
dotnet run -c Release --project tests/Cardsift.Detection.Fuzz -- --self-test 100000
```

## Seed corpus

`corpus/` holds starting inputs: published test card numbers only, never real card data.

## Bugs found so far

- A run of exactly 20 digits followed by `=` or `^` read past the 19-digit buffer and threw, which would have
  turned a whole file into a `scan_error`.
- Redaction kept the last 4 digits of a masked number; those digits plus the text after them could form a new
  valid number in the redacted text.
