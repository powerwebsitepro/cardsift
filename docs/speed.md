# Speed

## Full scans

Full scans of `C:\`. Images, video, audio and fonts are skipped.

| PC | Version | Mode | Files | Time |
|---|---|---|---|---|
| Developer's laptop | 0.3.0-beta.1 | `--fast`, administrator | 696,000, plus 739,000 inside archives | 37 min |
| Developer's laptop | 0.2.0-beta.1 | `--fast`, administrator | 757,000, plus 740,000 inside archives | 38 min |
| Developer's laptop | 0.1.0-beta.3 | `--fast`, administrator | 712,000 | 30 min |
| Beta tester's PC | 0.1.0-beta.2 | low priority, administrator | 355,000 | 1 h 33 min |
| Developer's laptop | 0.1.0-beta.2 | low priority, standard user | 620,000 | 2 h 39 min |

Archives are opened since version 0.2, and PDFs since 0.3. Version 0.1.0-beta.2 read one file at a time. Newer versions read two at a time in low-priority mode, so they should be faster than the last two rows.

## What affects the time

- **Antivirus.** It usually checks each file as cardsift opens it, and cardsift has to wait. With hundreds of thousands of files, opening them often takes longer than reading them.
- **Reading several files at once.** While one file waits for its check, others can be read. On the developer's laptop with `--fast`, four files at once read 3 to 4 times as many files a second as one at a time.
- **Low-priority mode.** It keeps the computer responsive, but reads about half as many files a second as `--fast`.
- **The disk.** A slower disk means a longer scan.

## The detector

On its own, without reading from a disk, the detector processes about 400 MB/s of log text on a laptop. See the [benchmarks](../benchmarks/README.md).
