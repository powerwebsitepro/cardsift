# Fuzzing the PDF parser

[SharpFuzz](https://github.com/Metalnem/sharpfuzz) with libFuzzer feeds the PDF parser (`Cardsift.Pdf`) generated
files and checks these properties for every one (`FuzzTarget.cs`):

1. **No crash** on any input, and none that takes longer than 10 seconds: what an input may decode to is limited, so
   a slow one is a stall.
2. **Buffer sizes don't matter**: the text of the pages is the same whether it's handed on 16 bytes or 64 KB at a
   time, and whether the LZW and ASCII85 decoders are read 7 bytes or 4 KB at a time.
3. **The text is clean**: valid UTF-8, with line breaks as its only control characters.
4. **Streams are where they should be**: inside the file, in order and without overlap.
5. **Nothing is left behind**: the decoders clear their work memory.

It takes the steps the scanner takes (`FileScanner.Pdf.cs`), but the scanner's own code isn't fuzzed: it needs
Windows. Annotations aren't read either; their content goes through the same code as a page's.

The `Nightly` workflow runs it for 30 minutes on Linux. Crashing inputs are uploaded as a workflow artifact, and an
issue is opened.

## Quick local check (any OS)

Checks the seeds, and runs the same properties on damaged copies of them, without libFuzzer:

```powershell
dotnet run -c Release --project tests/Cardsift.Pdf.Fuzz -- --self-test 100000
```

A failure prints the input in base64.

## Seed corpus

`Seeds.cs` builds the starting files: published test card numbers only, never real card data.
`--write-corpus <folder>` writes them out. `pdf.dict` lists words of the PDF format for libFuzzer.

## Bugs found so far

- An encrypted PDF with a 256-bit key and a cipher for shorter keys made the parser throw.
