# <picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/logo-dark.svg"><img src="docs/assets/logo-light.svg" alt="" width="48" height="48" align="absmiddle"></picture> cardsift

cardsift scans a Windows computer for payment card numbers (PANs) and magnetic stripe track 1 and track 2 data, and writes a report of where it found them. Full card numbers are never written to the report, the console or the logs.

## What it finds

- Card numbers written as one run of digits, or grouped with spaces or dashes (`4111 1111 1111 1111`), that pass brand range, length and Luhn checks.
- Track 1 and track 2 data, with or without start and end sentinels.
- Text in ASCII, UTF-8 and UTF-16 (little- and big-endian).
- Text on the pages of PDF files, including PDFs printed from a browser, filled-in form fields and the OCR text of scanned documents. A finding's `entry` in the report says which page (`page 3`).

## Usage

```powershell
cardsift                      # scan all of C:\
cardsift C:\Data C:\Exports   # scan only these folders or files
cardsift --exclude C:\Temp    # skip a folder (repeatable)
cardsift --fast               # don't run in low-priority background mode
cardsift --threads 1          # read one file at a time (default 2, or 4 with --fast)
```

While it runs, one line shows how far along the scan is, the estimated time left and the file being read. The estimate appears once cardsift has listed all the folders (it never reads a file to do that) and the scan has run for 30 seconds. Press P to pause the scan (for example, to free the disk for a while) and P again to resume; time spent paused is left out of the estimate. Ctrl+C stops the scan, even while paused, and still writes the summary. While it scans, Windows won't go to sleep for being idle (the screen can still turn off); closing a laptop's lid still puts it to sleep, and the scan carries on when it wakes.

```text
cardsift 1.2.3
Scan started:     2026-12-06 21:40:12
Press P to pause, Ctrl+C to stop.
42% done, about 1 h 5 min left | C:\Users\pat\Documents\exports\orders.csv
```

At the end (the numbers are only an example):

```text
Scan complete.
  Started:          2026-12-06 21:40:12
  Finished:         2026-12-06 23:02:47 (took 1 h 22 min)
  Run as:           administrator
  Files scanned:    412,907 (183.4 GB at 38.2 MB/s)
  Archives:         7,962 opened (96,512 files inside scanned)
  PDFs:             1,083 opened (21,940 pages scanned)
  Card data found:  4 in 3 files (2 high confidence, 1 low, 1 test number)
    C:\Users\pat\Documents\exports\orders.csv: 2 (first: 400012******9017, line 14)
    C:\Users\pat\Downloads\old-backup.bin: 1 (low confidence, first: 541234******1232, offset 5,120)
    C:\Users\pat\source\shop\PaymentTests.cs: 1 (test numbers, first: 411111******1111, line 40)
  Skipped:          57 (locked, access denied, ...: listed in the report)
  Containers:       131 (7z, RAR, ...: files inside not opened)
  Images:           61,532 (JPEG, PNG, ...: not scanned)
  Videos:           418 (MP4, MOV, ...: not scanned)
  Audio:            2,307 (MP3, WAV, ...: not scanned)
  Fonts:            1,126 (TTF, OTF, ...: not scanned)
  Errors:           0
  Report:           C:\Users\pat\cardsift\reports\cardsift-20261206-214012.jsonl
```

Run it as administrator to scan files your account can't normally read. As administrator, cardsift uses Windows backup rights (read only, the way backup programs work), so even files whose permissions shut out administrators are scanned. Without administrator rights it runs a limited scan and skips those files.

Reports are saved in `%USERPROFILE%\cardsift\reports\` as JSON Lines. Logs are saved in `%USERPROFILE%\cardsift\logs\`. That folder and the running `cardsift.exe` (which contains the published test card numbers) are never scanned; the report lists both as exclusions. Each finding in the report includes the masked number, the file's path, last-modified time, size and owner.

Each finding also has a confidence level, so real card data stands out from look-alikes:

| Level | Meaning |
|---|---|
| `high` | A card number in text, with a common length. Review these first. |
| `low` | Found in binary data, an unusual length (12, 13 or 17–19 digits), joined to a word by a hyphen (`VATIT-…`), part of a list of 4-digit groups (`1234 4111 1111 1111 1111`), or right after `:::` or a random seed call (`default_rng(`, `seed(`). Often an ID or random bytes, but can be real. |
| `test` | A number card brands and payment processors publish for testing, such as `4111 1111 1111 1111`. |

Each finding's `evidence` lists the rules behind its level (`test_number`, `binary`, `unusual_length`, `hyphenated_word`, `number_list`, `id_prefix`); it's empty for `high`. Every level counts as card data found (exit code 1), and the console lists files with high-confidence findings first. Times are local time with the UTC offset, for example `2026-12-06T21:40:12-05:00`.

| Exit code | Meaning |
|---|---|
| 0 | Nothing found |
| 1 | Card data found |
| 2 | Nothing found, but some files had unexpected errors, or the scan was stopped early |
| 3 | Error |

Files that are locked (such as `pagefile.sys` and the registry files), that your account can't read, or that disappear during the scan are skipped. They're listed in the report as `not_scanned` and don't change the exit code.

## Speed

The detector processes about 400 MB/s of typical log text and about 300 MB/s of UTF-16 text on a laptop CPU
(see [benchmarks](benchmarks/README.md)). A full disk scan is usually limited by the disk and by background mode,
which keeps the computer responsive. Opening each file (which antivirus checks) often takes longer than reading it,
so cardsift reads several files at once: 2 in background mode, 4 with `--fast`.

Full scans of `C:\` (the data read leaves out the images, videos, audio, fonts and archives that are skipped):

| PC | Version and mode | Files read | Data read | Time | Average |
|---|---|---|---|---|---|
| Owner's Windows 11 laptop | 0.1.0-beta.3, administrator, `--fast` (4 files at once) | 711,747 | 187 GB | 30 min | 103 MB/s |
| Owner's Windows 11 laptop | 0.1.0-beta.2, standard user, background mode (1 file at a time) | 619,618 | 148 GB | 2 h 39 min | 16 MB/s |
| A beta tester's PC | 0.1.0-beta.2, administrator, background mode (1 file at a time) | 355,107 | 126 GB | 1 h 33 min | 22 MB/s |

Times depend most on the disk, the antivirus and the mode: in the owner's measurements, background mode read about
half as many files a second as `--fast`.

## Download and verify

Download `cardsift.exe` and `SHA256SUMS.txt` from the [releases page](https://github.com/powerwebsitepro/cardsift/releases). It's a single file; no installer.

Check that the file is the one GitHub Actions built:

```powershell
gh attestation verify cardsift.exe --repo powerwebsitepro/cardsift
```

Or compare the checksum with `SHA256SUMS.txt`:

```powershell
(Get-FileHash cardsift.exe -Algorithm SHA256).Hash
```

cardsift isn't code-signed yet, so Windows SmartScreen may warn the first time you run it. See [Code signing policy](#code-signing-policy).

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

Status: signing is off for now, so releases are unsigned. SignPath Foundation turned down the first application (December 2026) because the project is new and not yet widely known. cardsift will apply again once it is better known. Once signing is on, every release is signed and published only after an approver approves it.

- Committers and reviewers: [repository owner](https://github.com/powerwebsitepro). Changes from anyone else are reviewed before they are merged.
- Approvers: [repository owner](https://github.com/powerwebsitepro).
- Only `cardsift.exe` built by the [Release workflow](.github/workflows/release.yml) from this repository's own source is signed. How it works: [docs/signing.md](docs/signing.md).

Privacy: This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

## Known gaps

- Card numbers inside longer runs of digits (for example fixed-width records) aren't detected.
- ZIP files, and Office files and other formats built on ZIP (DOCX, XLSX, PPTX, JAR, ...), are opened and the files inside scanned; a finding's `entry` in the report says where. gzip files (`.gz`, and `.tgz` with the tar inside) are decompressed and scanned; their findings have no `entry`. A ZIP or gzip file inside one is opened too, one level deep, up to 64 MB (`entry` is then `inner.zip > docs/a.csv`). Not opened: other compressed archives (7z, RAR, bzip2, xz, zstd, CAB), archives two levels down, and larger ZIPs inside. Password-protected, damaged or unusually compressed entries are listed as not scanned (`encrypted`, `damaged`, `unsupported_compression`; unusually compressed entries once per ZIP, with their number as `entries`), and a ZIP or gzip file that expands more than any real archive can (a ZIP bomb) as `archive_too_large`.
- In Word documents, a card number split across formatting runs (for example a change of font in the middle of it) isn't found. In Excel, a card number typed as a number is already cut to 15 digits in the file; numbers entered as text are found.
- PDFs are opened and the text of each page is rebuilt and scanned (`entry` is `page 3`), as are their other compressed parts, such as form field values (`entry` is `object 12`). Encrypted PDFs that open without a password (most encrypted PDFs, which only restrict printing or copying) are decrypted and read the same way; those that need a password are scanned raw only and listed as `encrypted`. PDFs inside ZIP or gzip files (including DOCX and XLSX) are opened too (`entry` is `docs/statement.pdf > page 3`). Not read yet: PDFs over 64 MB and PDFs attached to PDFs (scanned raw and listed as containers), pages compressed in rare ways such as RunLength (listed as `unsupported_compression`), and text in fonts that don't say which characters their glyphs are. A number whose digits are drawn far apart, such as one digit per box on a form, isn't found. Plain `.tar` files aren't compressed, so they are scanned.
- Image files (JPEG, PNG, GIF, BMP, TIFF, camera raw, WebP, ICO, HEIC, AVIF, PSD, JPEG 2000, JPEG XL and others) aren't scanned, so card numbers in photos or scans of cards aren't found. cardsift recognizes images by their contents, not their names, and counts them in the summary (`Images` on screen, `images_skipped` in the report).
- Video files (MP4, MOV, MKV, WebM, AVI, WMV, FLV, MPEG) aren't scanned either, and are counted the same way (`Videos`, `videos_skipped`). Nor are audio files (MP3, AAC, M4A, WAV, AIFF, FLAC, Ogg, MIDI, AMR), so card numbers read aloud in call recordings aren't found (`Audio`, `audio_skipped`). Font files (TTF, OTF, WOFF and others) are skipped too (`Fonts`, `fonts_skipped`).
- Cloud-only files (OneDrive, Dropbox placeholders) aren't downloaded or scanned.
- Only drive `C:\` is supported.
- Reading a file can update its "last accessed" date, if that Windows setting is on (check with `fsutil behavior query disablelastaccess`). cardsift never changes file dates itself; the report's first line says whether the setting was on (`last_access_updates`). If dates matter, for example in an incident investigation, make a forensic copy of the disk before scanning.

## Design

See [docs/design.md](docs/design.md). Testing a new version on your own computer and sending results back: [docs/beta-testing.md](docs/beta-testing.md).

## License

Apache 2.0. See [LICENSE](LICENSE).
